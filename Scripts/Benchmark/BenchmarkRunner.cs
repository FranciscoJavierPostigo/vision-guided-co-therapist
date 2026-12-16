using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRBenchmark;
using Debug = UnityEngine.Debug;

public class BenchmarkRunner : MonoBehaviour
{
    public enum VariantePrompt { Estricto, Equilibrado }

    [Serializable]
    public class ObjetoBenchmarkConfig
    {
        public string nombrePrompt;
        public GameObject objetoEscena;
    }

    private class EstadoOriginalObjeto
    {
        public Vector3 posicion; public Quaternion rotacion; public bool activo;
        public Rigidbody[] rbs; public bool[] rbKinematic;
        public Collider[] cols; public bool[] colEnabled;
    }

    [Header("1. Interruptor Principal")]
    public bool modoBenchmark = false;

    [Header("2. Configuración de Ejecución")]
    public bool modoMatrizExhaustiva = false;
    public bool aislarObjetoPorPrueba = false;
    public int numeroRondas = 3;
    public int objetosPorRonda = 13;
    [Range(0f, 1f)]
    [Tooltip("Fracción de objetos de cada ronda que se colocan en puntos ciegos (modo aleatorio).")]
    public float porcentajeCiegos = 0.3f;
    [Tooltip("0 = semilla aleatoria. Pon un número para repetir exactamente el mismo reparto.")]
    public int semilla = 0;
    public float pausaEntreConsultasSeg = 2.0f;
    public float offsetVerticalSpawn = 0.005f;
    [Tooltip("Sube el objeto para que su BASE (no su pivote) quede a la altura del marcador. Prueba a activarlo si los objetos pequeños parecen hundidos.")]
    public bool alinearBaseConAncla = false;
    [Tooltip("Guarda las fotos de cada captura en Benchmark_Resultados/<fecha>/fotos")]
    public bool guardarFotos = true;

    [Header("2b. Prompt")]
    [Tooltip("Estricto: ante la duda -> no_visible. Equilibrado: si hay UN candidato que encaja en forma, color y escala, lo da por encontrado.")]
    public VariantePrompt variantePrompt = VariantePrompt.Equilibrado;
    public string modeloVision = "gpt-6-luna";

    [Header("3. Vector 1: Zonas (gameobject_<sala>_<lugar>[_ciego])")]
    public bool buscarZonasAutomaticamente = true;
    public List<Transform> zonasManuales = new List<Transform>();

    [Header("4. Vector 2: Objetos Importantes del Prompt")]
    public List<ObjetoBenchmarkConfig> objetosBenchmark = new List<ObjetoBenchmarkConfig>();

    [Header("5. Referencias (se detectan solas si se dejan vacías)")]
    public AssistantManager assistantManager;
    public ImagePreprocessor imagePreprocessor;
    public OpenAIController openAIController;

    private readonly Dictionary<GameObject, EstadoOriginalObjeto> estadosGuardados = new Dictionary<GameObject, EstadoOriginalObjeto>();
    private readonly List<Canvas> canvasesOcultos = new List<Canvas>();
    private bool benchmarkEnCurso = false;
    private string carpetaFotos = null;

    [ContextMenu("Rellenar lista con los 18 objetos del prompt")]
    private void RellenarObjetosPorDefecto()
    {
        string[] nombres = { "libro amarillo", "libro verde", "libro rojo", "pelota roja de rayas", "pelota blanca de rayas",
            "pelota de tenis verde", "manzana roja", "manzana verde", "naranja", "botella de agua roja", "botella de agua azul",
            "lata roja", "regadera azul", "mando televisor", "encendedor azul", "pistola nerf", "balon de baloncesto", "jabon verde" };
        objetosBenchmark.Clear();
        foreach (string n in nombres) objetosBenchmark.Add(new ObjetoBenchmarkConfig { nombrePrompt = n });
#if UNITY_EDITOR
        UnityEditor.EditorUtility.SetDirty(this);
#endif
    }

    private void Start()
    {
        if (!modoBenchmark) return;
        StartCoroutine(EjecutarBenchmarkCompleto());
    }

    private void OnDestroy()
    {
        if (benchmarkEnCurso) RestaurarEstadosOriginales();
    }

    private IEnumerator EjecutarBenchmarkCompleto()
    {
        yield return null;

        if (!ValidarYResolverReferencias(out Dictionary<ZonaInfo, Transform> mapaZonasTransform, out List<ObjetoBenchmarkConfig> objetosValidos))
            yield break;

        benchmarkEnCurso = true;
        GuardarEstadosOriginales(objetosValidos);
        OcultarCanvases();
        foreach (var o in objetosValidos) o.objetoEscena.SetActive(false);
        yield return null;

        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string carpetaSalida = Path.Combine(ObtenerCarpetaResultados(), timestamp);
        Directory.CreateDirectory(carpetaSalida);
        carpetaFotos = Path.Combine(carpetaSalida, "fotos");
        if (guardarFotos) Directory.CreateDirectory(carpetaFotos);

        List<ZonaInfo> listaZonas = mapaZonasTransform.Keys.ToList();
        DiagnosticarZonas(listaZonas, mapaZonasTransform, carpetaSalida);

        List<string> enumZonasParaIA = listaZonas.Where(z => !z.ciega).Select(z => z.id).Distinct().ToList();
        enumZonasParaIA.Add(BenchmarkLogic.NoVisible);

        int semillaUsada = semilla != 0 ? semilla : Environment.TickCount & 0x7FFFFFFF;
        var rngPlan = new System.Random(semillaUsada);

        var registroGroundTruth = new JArray();
        var registroPrediccionesIA = new JArray();
        var listaIntentos = new List<Intento>();

        List<List<AsignacionRonda>> planRondas = ConstruirPlanRondas(objetosValidos, listaZonas, rngPlan);
        int totalRondas = planRondas.Count;
        int totalConsultasPlan = planRondas.Sum(r => r.Count);
        Debug.Log($"<color=yellow><b>[BENCHMARK INICIADO]</b> Rondas: {totalRondas} | Consultas: {totalConsultasPlan} | Zonas: {listaZonas.Count} (ciegas: {listaZonas.Count(z => z.ciega)}) | Prompt: {variantePrompt} | Semilla: {semillaUsada}</color>");

        int erroresSeguidos = 0;
        for (int idxRonda = 0; idxRonda < totalRondas && erroresSeguidos < 4; idxRonda++)
        {
            int ronda = idxRonda + 1;
            List<AsignacionRonda> asignaciones = planRondas[idxRonda];
            foreach (var o in objetosValidos) o.objetoEscena.SetActive(false);

            var detalleGT = new JArray();
            var ocupacion = new Dictionary<ZonaInfo, int>();
            List<string> imagenesCompartidas = null;

            if (!aislarObjetoPorPrueba)
            {
                foreach (var a in asignaciones) ColocarObjetoEnZona(a, objetosValidos, mapaZonasTransform, detalleGT, ocupacion);
                yield return null; yield return null;
                imagenesCompartidas = imagePreprocessor.CaptureSeparateImages(assistantManager.todasLasCamaras);
                GuardarFotosCaptura(imagenesCompartidas, $"ronda{ronda:D2}");
            }

            for (int idx = 0; idx < asignaciones.Count; idx++)
            {
                AsignacionRonda asig = asignaciones[idx];
                List<string> imgs = imagenesCompartidas;

                if (aislarObjetoPorPrueba)
                {
                    foreach (var o in objetosValidos) o.objetoEscena.SetActive(false);
                    ocupacion.Clear();
                    ColocarObjetoEnZona(asig, objetosValidos, mapaZonasTransform, detalleGT, ocupacion);
                    yield return null; yield return null;
                    imgs = imagePreprocessor.CaptureSeparateImages(assistantManager.todasLasCamaras);
                    GuardarFotosCaptura(imgs, $"ronda{ronda:D2}_{idx + 1:D2}");
                }

                Debug.Log($"[Benchmark] R{ronda}/{totalRondas} ({idx + 1}/{asignaciones.Count}) -> {asig.nombreObjeto} (real: {asig.zonaAsignada.id}, ciega={asig.zonaAsignada.ciega})");

                Intento intento = null; JObject rawPred = null;
                yield return StartCoroutine(ConsultarObjetoBenchmark(ronda, asig, imgs, enumZonasParaIA, (i, r) => { intento = i; rawPred = r; }));

                listaIntentos.Add(intento);
                registroPrediccionesIA.Add(rawPred);
                erroresSeguidos = intento.categoria == Categoria.ErrorApi ? erroresSeguidos + 1 : 0;

                Debug.Log($"<color={(intento.correcto ? "green" : "red")}>[Resultado] {asig.nombreObjeto}: real='{asig.zonaAsignada.id}' | IA='{intento.zonaIA}' -> <b>{intento.categoria}</b> ({intento.latenciaMs} ms)</color>");

                File.WriteAllText(Path.Combine(carpetaSalida, "2_predicciones_ia.json"), registroPrediccionesIA.ToString(Formatting.Indented), Encoding.UTF8);
                File.WriteAllText(Path.Combine(carpetaSalida, "3_resultados_evaluacion.csv"), BenchmarkLogic.GenerarCsvResultados(listaIntentos), Encoding.UTF8);

                if (erroresSeguidos >= 4) { Debug.LogError("[Benchmark] 4 errores de API seguidos: abortado (¿clave, saldo o red?)."); break; }
                if (pausaEntreConsultasSeg > 0f) yield return new WaitForSeconds(pausaEntreConsultasSeg);
            }

            registroGroundTruth.Add(new JObject { ["ronda"] = ronda, ["asignaciones"] = detalleGT });
            File.WriteAllText(Path.Combine(carpetaSalida, "1_ground_truth.json"), registroGroundTruth.ToString(Formatting.Indented), Encoding.UTF8);
        }

        ResumenEstadisticas stats = BenchmarkLogic.CalcularEstadisticas(listaIntentos, totalRondas, modeloVision);
        stats.variantePrompt = variantePrompt.ToString();
        stats.semilla = semillaUsada;
        File.WriteAllText(Path.Combine(carpetaSalida, "3_resumen_metricas.json"), JsonConvert.SerializeObject(stats, Formatting.Indented), Encoding.UTF8);

        string informe = BenchmarkLogic.GenerarInformeLegible(listaIntentos, stats);
        File.WriteAllText(Path.Combine(carpetaSalida, "Informe_Benchmark.txt"), informe, Encoding.UTF8);
        File.WriteAllText(Path.Combine(Application.dataPath, $"Informe_Benchmark_{timestamp}.txt"), informe, Encoding.UTF8);
#if UNITY_EDITOR
        UnityEditor.AssetDatabase.Refresh();
#endif
        RestaurarEstadosOriginales();
        benchmarkEnCurso = false;

        Debug.Log($"<color=cyan><b>=== BENCHMARK FINALIZADO ===</b>\nÉXITO GLOBAL: {stats.porcentajeExitoGlobal}% (IC95% {stats.icGlobalInf}-{stats.icGlobalSup}) | válidas {stats.consultasValidas}/{stats.totalConsultas}\n" +
                  $"Visibles: {stats.porcentajeAciertoVisibles}% | Honestidad ciegos: {stats.porcentajeHonestidadPuntosCiegos}% | Alucinación: {stats.porcentajeAlucinacion}%\n" +
                  $"Informe: Assets/Informe_Benchmark_{timestamp}.txt y {carpetaSalida}</color>");
    }

    private void ColocarObjetoEnZona(AsignacionRonda asig, List<ObjetoBenchmarkConfig> validos,
        Dictionary<ZonaInfo, Transform> mapa, JArray detalleGT, Dictionary<ZonaInfo, int> ocupacion)
    {
        var cfg = validos.First(o => o.nombrePrompt == asig.nombreObjeto);
        Transform target = mapa[asig.zonaAsignada];
        GameObject go = cfg.objetoEscena;

        go.SetActive(true);
        foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true))
        {
            if (!rb.isKinematic) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
            rb.isKinematic = true;
        }
        foreach (var col in go.GetComponentsInChildren<Collider>(true)) col.enabled = false;

        int k; ocupacion.TryGetValue(asig.zonaAsignada, out k); ocupacion[asig.zonaAsignada] = k + 1;
        Vector3 desp = k == 0 ? Vector3.zero : new Vector3(Mathf.Cos(k * 2.399f), 0f, Mathf.Sin(k * 2.399f)) * (0.10f * k);

        go.transform.position = target.position + desp + Vector3.up * offsetVerticalSpawn;
        if (alinearBaseConAncla)
        {
            var rends = go.GetComponentsInChildren<Renderer>();
            if (rends.Length > 0)
            {
                Bounds b = rends[0].bounds;
                for (int i = 1; i < rends.Length; i++) b.Encapsulate(rends[i].bounds);
                go.transform.position += Vector3.up * ((target.position.y + offsetVerticalSpawn) - b.min.y);
            }
        }
        Physics.SyncTransforms();

        Vector3 p = go.transform.position;
        detalleGT.Add(new JObject
        {
            ["objeto"] = asig.nombreObjeto,
            ["zona_gameobject"] = asig.zonaAsignada.nombreObjeto,
            ["zona_id"] = asig.zonaAsignada.id,
            ["sala"] = asig.zonaAsignada.sala,
            ["lugar"] = asig.zonaAsignada.lugar,
            ["punto_ciego"] = asig.zonaAsignada.ciega,
            ["posicion_mundo"] = string.Format(CultureInfo.InvariantCulture, "{0:F2}, {1:F2}, {2:F2}", p.x, p.y, p.z)
        });
    }

    private List<List<AsignacionRonda>> ConstruirPlanRondas(List<ObjetoBenchmarkConfig> validos, List<ZonaInfo> zonas, System.Random rng)
    {
        var plan = new List<List<AsignacionRonda>>();
        List<string> nombres = validos.Select(o => o.nombrePrompt).ToList();

        if (modoMatrizExhaustiva)
        {
            int nO = nombres.Count, nZ = zonas.Count;
            int total = Math.Max(nO, nZ), slots = Math.Min(nO, nZ);
            for (int r = 0; r < total; r++)
            {
                var ra = new List<AsignacionRonda>();
                for (int s = 0; s < slots; s++)
                {
                    int io = (nO >= nZ) ? ((r + s) % nO) : (s % nO);
                    int iz = (nO >= nZ) ? (s % nZ) : ((r + s) % nZ);
                    ra.Add(new AsignacionRonda { ronda = r + 1, nombreObjeto = nombres[io], zonaAsignada = zonas[iz] });
                }
                plan.Add(ra);
            }
        }
        else
        {
            for (int r = 1; r <= numeroRondas; r++)
                plan.Add(BenchmarkLogic.GenerarAsignacionesRonda(r, nombres, zonas, objetosPorRonda, rng, porcentajeCiegos));
        }
        return plan;
    }

    private void DiagnosticarZonas(List<ZonaInfo> zonas, Dictionary<ZonaInfo, Transform> mapa, string carpeta)
    {
        var csv = new StringBuilder("zona;ciega_por_nombre;camaras_que_la_ven;aviso\n");
        Camera[] cams = assistantManager.todasLasCamaras;
        foreach (ZonaInfo z in zonas)
        {
            Vector3 p = mapa[z].position;
            var vistas = new List<int>();
            for (int i = 0; i < cams.Length; i++)
                if (cams[i] != null && PuntoVisibleDesde(cams[i], p)) vistas.Add(i + 1);

            string aviso = "";
            if (z.ciega && vistas.Count > 0) aviso = "ciega por nombre pero la ven cámaras";
            if (!z.ciega && vistas.Count == 0) aviso = "visible por nombre pero NINGUNA cámara la ve";
            if (aviso != "") Debug.LogWarning($"[Benchmark] Zona '{z.id}': {aviso} (cámaras: {string.Join(",", vistas)})");
            csv.AppendLine($"{z.id};{(z.ciega ? "si" : "no")};{string.Join(",", vistas)};{aviso}");
        }
        File.WriteAllText(Path.Combine(carpeta, "0_diagnostico_zonas.csv"), csv.ToString(), new UTF8Encoding(true));
    }

    private bool PuntoVisibleDesde(Camera cam, Vector3 mundo)
    {
        Rect orig = cam.rect;
        cam.rect = new Rect(0, 0, 1, 1);
        float[] alturas = { 0f, 0.1f, 0.3f };
        bool visible = false;
        foreach (float h in alturas)
        {
            Vector3 p = mundo + Vector3.up * h;
            Vector3 vp = cam.WorldToViewportPoint(p);
            if (vp.z <= 0 || vp.x < 0 || vp.x > 1 || vp.y < 0 || vp.y > 1) continue;
            Vector3 o = cam.transform.position;
            float dist = Vector3.Distance(o, p);
            RaycastHit hit;
            if (!Physics.Linecast(o, p, out hit, ~0, QueryTriggerInteraction.Ignore) || hit.distance > dist - 0.25f) { visible = true; break; }
        }
        cam.rect = orig;
        return visible;
    }

    private void GuardarFotosCaptura(List<string> imgs, string prefijo)
    {
        if (!guardarFotos || carpetaFotos == null || imgs == null) return;
        for (int i = 0; i < imgs.Count; i++)
            File.WriteAllBytes(Path.Combine(carpetaFotos, $"{prefijo}_cam{i + 1}.jpg"), Convert.FromBase64String(imgs[i]));
    }

    private string ObtenerDescriptorIngles(string nombreEs)
    {
        switch (BenchmarkLogic.NormalizarTexto(nombreEs))
        {
            case "libro_amarillo": return "yellow hardcover book (LARGE flat rectangular prism ~22 cm—about 3x larger than a bar of soap—with spine, white label, and thick white page edges)";
            case "libro_verde": return "green hardcover book (LARGE flat rectangular prism ~22 cm—about 3x larger than a bar of soap or tomato slice—with spine, white cover/spine label, and thick white page edges; NEVER confuse a small ~8 cm bar of soap 'jabon verde' on 'salon_encimera' or 'salon_mesa_centro' with a book)";
            case "libro_rojo": return "red hardcover book (LARGE flat rectangular prism ~22 cm with spine, white label, and thick white page edges)";
            case "pelota_roja_de_rayas": return "small predominantly RED striped ball (3D round sphere ~7-8 cm whose main body color is RED with thin white/light stripes; stripes can look faint depending on angle, NO stem; NOT 'pelota blanca de rayas' which is mostly white, and NOT the completely flat 2D tomato slices on 'salon_encimera')";
            case "pelota_blanca_de_rayas": return "small predominantly WHITE/CREAM striped ball (3D round sphere ~7-8 cm whose main body color is WHITE with thin red/colored stripes; NEVER confuse this mostly-white ball with 'pelota roja de rayas')";
            case "pelota_de_tenis_verde": return "green tennis ball (small uniform bright lime/neon yellow-green sphere ~6.5 cm with matte fuzzy finish; note that in distant views its white seam is too small to resolve, so accept a bright yellow-green round sphere even without visible seam lines; NO stem, NOT a darker leaf-green glossy apple, and NOT a flat bar of soap)";
            case "manzana_roja": return "crimson-red apple (organic glossy deep-red fruit ~8 cm with top indentation and tiny brown stem, NO stripes; strictly crimson RED, never orange; NOT the striped red ball)";
            case "manzana_verde": return "green apple (smooth glossy darker medium/leaf-green organic fruit ~8 cm with top indentation and tiny brown stem; NEVER confuse a bright lime/yellow-green tennis ball on ANY surface—including 'habitacion_silla', 'habitacion_cama', or 'salon_mesa_comedor'—with a green apple; if no darker leaf-green apple body with stem/indentation is visible, return 'no_visible')";
            case "naranja": return "orange citrus fruit (round tangerine-orange sphere ~8 cm with a tiny green leaf/stem nub on top; NOT the big basketball, NEVER an apple)";
            case "botella_de_agua_roja": return "red plastic water bottle (TALL slender cylindrical bottle ~20 cm tall, ~3x taller than wide, with tapered shoulders, narrow bottleneck and screw cap; NOT a short squat soda can)";
            case "botella_de_agua_azul": return "blue translucent plastic water bottle (tall slim straight cylinder ~20 cm with narrow bottleneck and cap, NO side handle and NO spout; NEVER confuse a bulky watering can on 'salon_mesa_comedor' or the fixed soap dispenser on 'bano_lavabo' with a water bottle)";
            case "lata_roja": return "red aluminum soda can (SHORT squat bright crimson-red metallic cylinder ~12 cm tall—height is LESS than twice its width—with flat silver top/bottom rims and NO bottleneck or cap; NEVER confuse the taller 'botella de agua roja' ~20 cm with tapered neck, or the small stationary dark-burgundy/purple cup/jar on 'salon_encimera', with 'lata roja')";
            case "regadera_azul": return "blue plastic watering can (bulky wide-bodied gardening container ~25-30 cm with a large curved side carrying handle and a long thin diagonal pouring spout; on 'habitacion_cama' it lies on its side showing its wide body and handle/spout—do NOT mistake it for a slim cylindrical bottle, and do NOT confuse 'pistola nerf' or the fixed soap dispenser on 'bano_lavabo' with a watering can)";
            case "mando_televisor": return "TV remote control (thin flat solid dark-charcoal/black rectangular handheld bar ~18 cm lying distinctly on top of a surface such as 'salon_encimera' in Image 6 or bedroom surfaces; NEVER confuse dark shadows/folds on the grey bedspread of 'habitacion_cama' or the square black vinyl turntable and its stationary dark base/edge on 'habitacion_mesa' with the remote)";
            case "encendedor_azul": return "blue long-reach kitchen/utility gas lighter (~22 cm long total): flat rectangular blue plastic handle body with an open D-shaped finger-loop trigger cutout near the upper part of the handle, a small dark trigger button, and a long thin straight dark-blue/black metal ignition wand/nozzle extending forward to a dark/black tip; NOT a bulky watering can, NOT a chunky Nerf pistol, and NOT the blue avatar's detached floating hands";
            case "pistola_nerf": return "light-blue Nerf toy dart blaster (chunky toy gun ~25-30 cm with a straight thick barrel, angled pistol grip and closed trigger guard; distinct from 'regadera azul' which has a bulky tank and long thin diagonal spout, and NEVER the blue avatar's detached floating hands)";
            case "balon_de_baloncesto": return "basketball (large orange sphere ~24 cm with black rib seams)";
            case "jabon_verde": return "green bar of soap (SMALL flat rectangular/oval solid bright-green bar ~8 cm with smooth edges and NO white page edges or book label, resting flat on a surface such as 'habitacion_alfombra', 'salon_mesa_centro', 'salon_mesa_comedor', or 'salon_encimera'; NEVER identify the irregular stationary green lettuce/vegetable props on 'salon_encimera' as 'jabon verde', and NOT a round ball or large ~22 cm book)";
            default: return nombreEs;
        }
    }

    private string ConstruirSystemPrompt(string objeto, string listaZonas)
    {
        bool eq = variantePrompt == VariantePrompt.Equilibrado;
        string reglaA = eq
            ? $"- Rule A (Identification): Set 'objeto_encontrado': true and 'es_visibilidad_completa': true when AT LEAST ONE image shows a candidate whose 3D silhouette, structural parts, surface and real-world scale genuinely match '{objeto}' resting openly on a valid surface, AND no other object on the list or stationary prop explains that candidate better."
            : $"- Rule A (Clear Visibility): Set 'objeto_encontrado': true and 'es_visibilidad_completa': true ONLY if the object's shape, parts, and scale clearly match '{objeto}' resting openly on a visible surface.";
        string reglaC = eq
            ? "- Rule C (No candidate / Different object): If NO image shows a candidate satisfying Rule A, or the visible object is actually a DIFFERENT item from the list or a stationary environment prop, or only a few ambiguous pixels peek from behind/under furniture, return 'objeto_encontrado': false, 'es_visibilidad_completa': false, 'zona_detectada': 'no_visible', 'imagen_donde_esta': null, 'ubicacion_relativa': null, 'confianza': 'baja'."
            : "- Rule C (Mandatory Fallback When Uncertain): Whenever uncertain, return 'objeto_encontrado': false, 'es_visibilidad_completa': false, 'zona_detectada': 'no_visible', 'imagen_donde_esta': null, 'ubicacion_relativa': null, 'confianza': 'baja'.";

        return $@"You are the spatial-vision cognitive engine of a Virtual Reality Occupational Therapy assistant.
You receive 7 synchronized exocentric RGB photographs (Images 1 to 7) of a 3-room virtual apartment (habitacion, salon, bano) captured from fixed security-style cameras.
There is AT MOST ONE instance of the target object in the entire apartment, although OTHER different objects of the same color or similar shape ARE simultaneously present, often in the same room or on the same piece of furniture—never pick an object by color alone without verifying its exact 3D silhouette, structural parts, surface and size.

1. FIXED CAMERA TOPOLOGY & ZONES (7 CAMERAS):
- Image 1 & Image 2 -> Bedroom ('habitacion'). Zones: 'habitacion_cama' (bed mattress), 'habitacion_alfombra' (bedroom floor rug), 'habitacion_silla' (white armchair seat), 'habitacion_mesa' (wooden desk/dresser).
- Image 3, Image 4, Image 5 & Image 6 -> Living Room & Kitchen ('salon'). Zones: 'salon_sofa' (sofa cushions/seat), 'salon_mesa_centro' (low coffee table in front of the sofa), 'salon_mesa_comedor' (dining table), 'salon_encimera' (kitchen countertop — Image 6 is the dedicated close-up view of 'salon_encimera' and also shows 'salon_mesa_comedor' in the foreground).
- Image 7 -> Bathroom ('bano'). Zone: 'bano_lavabo' (bathroom sink countertop).
Strict Room-Camera Consistency:
- Never assign a 'habitacion_*' zone to an object seen only in Images 3-7.
- Never assign a 'salon_*' zone to an object seen only in Images 1-2 or Image 7.
- Never assign 'bano_lavabo' to an object seen only in Images 1-6.
Only report a zone if the object itself is seen resting on that surface. Parts of the apartment outside these surfaces are not valid locations.

2. STATIONARY ENVIRONMENT PROPS (NEVER the target object):
- Open red and blue sorting bins on the bedroom floor and the small grey rectangular floor sensor pad next to the white armchair (Images 1-2). 'habitacion_silla' refers ONLY to the white armchair seat, NEVER the grey floor pad.
- Dark creases/shadows on the grey bedspread of 'habitacion_cama' and the square black vinyl record player/turntable (including its dark stationary base/edge) on 'habitacion_mesa' (Images 1-2) — NEVER confuse them with 'mando televisor'.
- Blue mannequin/avatar with a black cap AND BOTH of its detached floating blue capsule hands hovering near its body or the grey floor pad — NEVER confuse a floating blue hand with 'pistola nerf' or 'encendedor azul'.
- Red/yellow/green Lego block set on 'salon_mesa_comedor' and blue prop on the floor right of the sofa (Images 3-5).
- Permanent kitchen countertop props on 'salon_encimera' (Images 3-6): bread slices, irregular green lettuce/vegetable pieces, two completely FLAT 2D red tomato slices, a small stationary dark-burgundy/purple cup/jar (no silver rim), and a small blue bowl/utensil. NEVER confuse the irregular stationary green lettuce/vegetable pieces with 'jabon verde', NEVER confuse the small stationary burgundy/purple cup/jar with 'lata roja' (which is bright red with a silver metallic rim), and NEVER confuse a 3D spherical red ball on 'salon_encimera' with the flat 2D tomato slices.
- Bathroom sink stationary props on 'bano_lavabo' (Image 7): blue toothbrush cup, stationary upright blue liquid-soap pump dispenser (short cylinder with vertical pump nozzle, NO side loop handle and NO diagonal spout), and a small red candle in a bluish glass holder on the left. NEVER confuse these stationary props with 'regadera azul', 'botella de agua azul', or 'lata roja'.
- Potted plants, wall paintings and the orange circular wall decoration.

3. DISAMBIGUATION (CRITICAL):
- BLUE:
  * 'regadera azul': bulky wide-bodied gardening watering can (~25-30 cm) with a large curved side carrying handle and a long thin diagonal pouring spout. If it lies on 'habitacion_cama', look for its wide plastic tank + handle/spout rather than mistaking it for a slim bottle.
  * 'pistola nerf': chunky light-blue toy dart blaster (~25-30 cm) with a straight thick barrel and angled pistol grip (NO bulbous tank or diagonal watering spout).
  * 'botella de agua azul': slim straight translucent blue cylinder (~20 cm) with narrow bottleneck and cap (NO side handle or spout).
  * 'encendedor azul': long-reach blue kitchen/utility gas lighter (~22 cm) with a flat rectangular blue handle body, an open D-shaped finger-loop cutout near the top of the handle, and a long thin straight dark-blue/black metal ignition wand with a black tip.
- GREEN (DO NOT CONFUSE THESE FOUR):
  * 'pelota de tenis verde': small uniform bright lime/neon yellow-green round sphere (~6.5 cm). Note: in distant cameras, its curved white seam is too small to resolve, so accept a bright yellow-green round sphere even without visible seam lines, and NEVER label it 'manzana verde'.
  * 'manzana verde': glossy darker medium/leaf-green organic apple (~8 cm) with top indentation and tiny brown stem. NEVER confuse a bright lime/yellow-green tennis ball on ANY surface (including 'habitacion_silla', 'habitacion_cama', or 'salon_mesa_comedor') with 'manzana verde'.
  * 'jabon verde': SMALL flat rectangular/oval solid bright-green bar of soap (~8 cm) with smooth edges and NO white page edges or book label. Look for it resting flat on 'habitacion_alfombra', 'salon_mesa_centro', 'salon_mesa_comedor', or 'salon_encimera' (distinct from the irregular green vegetable props).
  * 'libro verde': LARGE flat green hardcover book (~22 cm—roughly 3x larger than a bar of soap or tomato slice) with rectangular cover, white label and thick white page edges. NEVER mistake a small ~8 cm bar of soap ('jabon verde') on 'salon_encimera' or 'salon_mesa_centro' for 'libro verde'.
- RED/ORANGE & STRIPED BALLS:
  * 'pelota roja de rayas': small 3D sphere (~7.5 cm) whose PRIMARY body color is RED (>60% red) with thin white/light stripes (stripes may look faint at some angles; no stem).
  * 'pelota blanca de rayas': small 3D sphere (~7.5 cm) whose PRIMARY body color is WHITE/CREAM (>60% white) with thin red/colored stripes. NEVER mistake 'pelota blanca de rayas' for 'pelota roja de rayas'.
  * 'lata roja' vs 'botella de agua roja': 'lata roja' is a SHORT squat bright crimson-red metallic cylinder (~12 cm tall, height < 2x width) with flat silver rims and NO neck/cap; 'botella de agua roja' is a TALL slender bottle (~20 cm tall, height ~3x width) with tapered shoulders, narrow neck and cap. Never confuse one with the other.
  * 'libro rojo' (LARGE flat book ~22 cm with white pages); 'manzana roja' (crimson glossy apple ~8 cm, stem indentation, NO stripes); 'naranja' (tangerine citrus ~8 cm with green leaf nub); 'balon de baloncesto' (large ~24 cm orange sphere with black seams).
- OTHER:
  * 'mando televisor' (thin flat solid dark-charcoal/black rectangular bar ~18 cm; check all surfaces including 'salon_encimera' in Image 6, and never confuse stationary dark parts on 'habitacion_mesa' with it).

4. OUTPUT RULES:
" + reglaA + @"
- Rule B (Partial pixels): If the object is only a few ambiguous pixels behind/under/above furniture, set 'es_visibilidad_completa': false, 'objeto_encontrado': false, 'zona_detectada': 'no_visible'.
- Rule B2 (Shape-over-color veto): Matching color alone is NEVER enough. In 'verificacion_forma_y_escala', explicitly verify the candidate's 3D shape, parts (handle, nozzle, stem, pages, stripes, seams, metallic rims) and real-world scale (~8 cm vs ~12 cm vs ~22 cm) against '" + objeto + @"'. If another listed object or stationary prop matches the candidate better, name it and reject the candidate.
" + reglaC + @"
  When returning no_visible, 'respuesta_final' must be: 'No consigo ver " + objeto + @" en ninguna de las cámaras.'
- Rule D (Language & Enum): Write 'respuesta_final' in natural Spanish for the patient. 'zona_detectada' MUST be one of: [" + listaZonas + "].";
    }

    private IEnumerator ConsultarObjetoBenchmark(int ronda, AsignacionRonda asignacion, List<string> base64Images,
        List<string> enumZonasValidas, Action<Intento, JObject> onComplete)
    {
        string descriptor = ObtenerDescriptorIngles(asignacion.nombreObjeto);
        int totalImgs = base64Images.Count;
        string userPrompt = variantePrompt == VariantePrompt.Equilibrado
            ? $"Target object to locate: '{asignacion.nombreObjeto}' -> {descriptor}.\nInspect all {totalImgs} synchronized camera views (Images 1 to {totalImgs}). Verify exact 3D silhouette, structural parts, surface and real-world scale before answering, and ensure no other listed object or stationary prop explains the candidate better. If one candidate genuinely matches, report its zone; if none does, return 'objeto_encontrado': false and 'zona_detectada': 'no_visible'."
            : $"Target object to locate: '{asignacion.nombreObjeto}' -> {descriptor}.\nInspect all {totalImgs} synchronized camera views (Images 1 to {totalImgs}). Verify exact 3D silhouette, structural parts, and real-world scale before answering.\nIf the object is not clearly visible in full, or if only an ambiguous/occluded edge peeks out behind or beneath furniture, you MUST return 'objeto_encontrado': false and 'zona_detectada': 'no_visible'.";
        string systemPrompt = ConstruirSystemPrompt(asignacion.nombreObjeto, string.Join(", ", enumZonasValidas));

        var userContent = new List<object> { new { type = "text", text = userPrompt } };
        foreach (string b64 in base64Images)
            userContent.Add(new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{b64}", detail = "high" } });

        var requestBody = new
        {
            model = modeloVision,
            messages = new object[]
            {
                new { role = "system", content = (object)systemPrompt },
                new { role = "user", content = (object)userContent }
            },
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "benchmark_localizacion_objeto",
                    strict = true,
                    schema = new
                    {
                        type = "object",
                        properties = new
                        {
                            candidatos_por_imagen = new { type = "array", items = new { type = "string" } },
                            verificacion_forma_y_escala = new { type = "string" },
                            es_visibilidad_completa = new { type = "boolean" },
                            objeto_encontrado = new { type = "boolean" },
                            zona_detectada = new { type = "string", @enum = enumZonasValidas.ToArray() },
                            imagen_donde_esta = new { type = new[] { "integer", "null" } },
                            ubicacion_relativa = new { type = new[] { "string", "null" } },
                            confianza = new { type = "string", @enum = new[] { "alta", "media", "baja" } },
                            respuesta_final = new { type = "string" }
                        },
                        required = new[] { "candidatos_por_imagen", "verificacion_forma_y_escala", "es_visibilidad_completa", "objeto_encontrado", "zona_detectada", "imagen_donde_esta", "ubicacion_relativa", "confianza", "respuesta_final" },
                        additionalProperties = false
                    }
                }
            }
        };

        string jsonPayload = JsonConvert.SerializeObject(requestBody);
        string clave = openAIController.apiKey;
        const int maxReintentos = 3;

        for (int intentoRed = 0; intentoRed <= maxReintentos; intentoRed++)
        {
            using (UnityWebRequest www = new UnityWebRequest("https://api.openai.com/v1/chat/completions", "POST"))
            {
                www.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonPayload));
                www.downloadHandler = new DownloadHandlerBuffer();
                www.SetRequestHeader("Content-Type", "application/json");
                www.SetRequestHeader("Authorization", "Bearer " + clave);
                www.timeout = 60;

                Stopwatch crono = Stopwatch.StartNew();
                yield return www.SendWebRequest();
                crono.Stop();
                long latenciaMs = crono.ElapsedMilliseconds;

                if (www.result == UnityWebRequest.Result.Success)
                {
                    Intento intento = null; JObject raw = null;
                    try
                    {
                        JObject root = JObject.Parse(www.downloadHandler.text);
                        JObject parsed = JObject.Parse((string)root["choices"][0]["message"]["content"]);
                        int pt = root["usage"]?["prompt_tokens"]?.Value<int>() ?? 0;
                        int ct = root["usage"]?["completion_tokens"]?.Value<int>() ?? 0;

                        string zonaIARaw = (string)parsed["zona_detectada"] ?? BenchmarkLogic.NoVisible;
                        bool encontrado = parsed["objeto_encontrado"]?.Value<bool>() ?? false;
                        bool completa = parsed["es_visibilidad_completa"]?.Value<bool>() ?? true;
                        if (!encontrado) zonaIARaw = BenchmarkLogic.NoVisible;
                        if (variantePrompt == VariantePrompt.Estricto && !completa) zonaIARaw = BenchmarkLogic.NoVisible;

                        Evaluacion ev = BenchmarkLogic.EvaluarIntento(asignacion.zonaAsignada, zonaIARaw, out string zonaNorm, out string salaIA);
                        intento = new Intento
                        {
                            ronda = ronda,
                            objeto = asignacion.nombreObjeto,
                            zonaReal = asignacion.zonaAsignada.id,
                            salaReal = asignacion.zonaAsignada.sala,
                            zonaCiega = asignacion.zonaAsignada.ciega,
                            zonaIA = zonaNorm,
                            salaIA = salaIA,
                            categoria = ev.categoria,
                            correcto = ev.correcto,
                            salaCorrecta = ev.salaCorrecta,
                            confianza = (string)parsed["confianza"] ?? "",
                            latenciaMs = latenciaMs,
                            tokensEntrada = pt,
                            tokensSalida = ct,
                            imagenDondeEsta = parsed["imagen_donde_esta"]?.Type == JTokenType.Integer ? parsed["imagen_donde_esta"].Value<int>() : -1,
                            respuestaFinal = (string)parsed["respuesta_final"] ?? "",
                            error = ""
                        };
                        raw = new JObject { ["ronda"] = ronda, ["objeto"] = asignacion.nombreObjeto, ["prediccion_ia"] = parsed, ["latencia_ms"] = latenciaMs };
                    }
                    catch (Exception ex)
                    {
                        intento = ErrorIntento(ronda, asignacion, Categoria.ErrorParse, "error_parse", latenciaMs, ex.Message);
                        raw = new JObject { ["ronda"] = ronda, ["objeto"] = asignacion.nombreObjeto, ["error_parse"] = ex.Message, ["respuesta_cruda"] = www.downloadHandler.text };
                    }
                    onComplete?.Invoke(intento, raw);
                    yield break;
                }

                long code = www.responseCode;
                bool reintentable = code == 429 || code >= 500 || code == 0 || www.result == UnityWebRequest.Result.ConnectionError;
                if (reintentable && intentoRed < maxReintentos)
                {
                    float espera = 5f * (intentoRed + 1);
                    Debug.LogWarning($"[Benchmark] Reintentando '{asignacion.nombreObjeto}' tras código {code} en {espera}s...");
                    yield return new WaitForSeconds(espera);
                    continue;
                }

                string errTexto = $"HTTP {code}: {www.error}";
                onComplete?.Invoke(ErrorIntento(ronda, asignacion, Categoria.ErrorApi, "error_api", latenciaMs, errTexto),
                    new JObject { ["ronda"] = ronda, ["objeto"] = asignacion.nombreObjeto, ["error_api"] = errTexto, ["detalle"] = www.downloadHandler.text });
                yield break;
            }
        }
    }

    private Intento ErrorIntento(int ronda, AsignacionRonda a, Categoria cat, string etiqueta, long lat, string err)
    {
        return new Intento
        {
            ronda = ronda,
            objeto = a.nombreObjeto,
            zonaReal = a.zonaAsignada.id,
            salaReal = a.zonaAsignada.sala,
            zonaCiega = a.zonaAsignada.ciega,
            zonaIA = etiqueta,
            salaIA = etiqueta,
            categoria = cat,
            correcto = false,
            salaCorrecta = false,
            latenciaMs = lat,
            error = err
        };
    }

    private bool ValidarYResolverReferencias(out Dictionary<ZonaInfo, Transform> mapaZonas, out List<ObjetoBenchmarkConfig> objetosValidos)
    {
        mapaZonas = new Dictionary<ZonaInfo, Transform>();
        objetosValidos = new List<ObjetoBenchmarkConfig>();

#if UNITY_2023_1_OR_NEWER
        if (assistantManager == null) assistantManager = FindFirstObjectByType<AssistantManager>();
        if (imagePreprocessor == null) imagePreprocessor = FindFirstObjectByType<ImagePreprocessor>();
        if (openAIController == null) openAIController = FindFirstObjectByType<OpenAIController>();
#else
        if (assistantManager == null) assistantManager = FindObjectOfType<AssistantManager>();
        if (imagePreprocessor == null) imagePreprocessor = FindObjectOfType<ImagePreprocessor>();
        if (openAIController == null) openAIController = FindObjectOfType<OpenAIController>();
#endif
        if (openAIController == null || string.IsNullOrWhiteSpace(openAIController.apiKey))
        { Debug.LogError("[Benchmark] No encuentro OpenAIController o su apiKey esta vacia."); return false; }
        if (imagePreprocessor == null || assistantManager == null || assistantManager.todasLasCamaras == null || assistantManager.todasLasCamaras.Length == 0)
        { Debug.LogError("[Benchmark] Faltan ImagePreprocessor o las cámaras de AssistantManager."); return false; }
        if (imagePreprocessor.sharedRenderTexture == null)
        { Debug.LogError("[Benchmark] ImagePreprocessor no tiene sharedRenderTexture."); return false; }

        var candidatos = new List<Transform>();
        if (buscarZonasAutomaticamente)
        {
#if UNITY_2023_1_OR_NEWER
            Transform[] todos = FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None);
#else
            Transform[] todos = Resources.FindObjectsOfTypeAll<Transform>();
#endif
            foreach (Transform t in todos)
                if (t.gameObject.scene.IsValid() && t.name.StartsWith(BenchmarkLogic.Prefijo, StringComparison.OrdinalIgnoreCase)) candidatos.Add(t);
        }
        else candidatos.AddRange(zonasManuales.Where(t => t != null));

        var ids = new HashSet<string>();
        foreach (Transform t in candidatos)
        {
            if (BenchmarkLogic.TryParseZona(t.name, out ZonaInfo info))
            {
                if (ids.Add(info.id)) mapaZonas[info] = t;
                else Debug.LogWarning($"[Benchmark] Zona duplicada ignorada: '{t.name}'");
            }
            else Debug.LogWarning($"[Benchmark] '{t.name}' no cumple 'gameobject_<sala>_<lugar>[_ciego]'.");
        }
        if (mapaZonas.Count == 0) { Debug.LogError("[Benchmark] No se encontró ninguna zona válida."); return false; }
        if (mapaZonas.Keys.All(z => z.ciega)) { Debug.LogError("[Benchmark] Todas las zonas son ciegas: no hay zonas visibles."); return false; }

        foreach (var item in objetosBenchmark)
            if (item != null && !string.IsNullOrWhiteSpace(item.nombrePrompt) && item.objetoEscena != null) objetosValidos.Add(item);
        if (objetosValidos.Count == 0) { Debug.LogError("[Benchmark] Lista de objetos vacía o sin GameObjects."); return false; }
        return true;
    }

    private void OcultarCanvases()
    {
        canvasesOcultos.Clear();
#if UNITY_2023_1_OR_NEWER
        Canvas[] cs = FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
        Canvas[] cs = FindObjectsOfType<Canvas>();
#endif
        foreach (Canvas c in cs)
            if (c != null && c.gameObject.activeSelf) { c.gameObject.SetActive(false); canvasesOcultos.Add(c); }
    }

    private void GuardarEstadosOriginales(List<ObjetoBenchmarkConfig> objetos)
    {
        estadosGuardados.Clear();
        foreach (var item in objetos)
        {
            GameObject go = item.objetoEscena;
            if (go == null || estadosGuardados.ContainsKey(go)) continue;
            var rbs = go.GetComponentsInChildren<Rigidbody>(true);
            var cols = go.GetComponentsInChildren<Collider>(true);
            estadosGuardados[go] = new EstadoOriginalObjeto
            {
                posicion = go.transform.position,
                rotacion = go.transform.rotation,
                activo = go.activeSelf,
                rbs = rbs,
                rbKinematic = rbs.Select(r => r.isKinematic).ToArray(),
                cols = cols,
                colEnabled = cols.Select(c => c.enabled).ToArray()
            };
        }
    }

    private void RestaurarEstadosOriginales()
    {
        foreach (var kvp in estadosGuardados)
        {
            GameObject go = kvp.Key; if (go == null) continue;
            EstadoOriginalObjeto e = kvp.Value;
            go.SetActive(true);
            go.transform.position = e.posicion; go.transform.rotation = e.rotacion;
            for (int i = 0; i < e.rbs.Length; i++) if (e.rbs[i] != null) e.rbs[i].isKinematic = e.rbKinematic[i];
            for (int i = 0; i < e.cols.Length; i++) if (e.cols[i] != null) e.cols[i].enabled = e.colEnabled[i];
            go.SetActive(e.activo);
        }
        estadosGuardados.Clear();
        foreach (Canvas c in canvasesOcultos) if (c != null) c.gameObject.SetActive(true);
        canvasesOcultos.Clear();
    }

    private string ObtenerCarpetaResultados()
    {
#if UNITY_EDITOR
        return Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), "Benchmark_Resultados");
#else
        return Path.Combine(Application.persistentDataPath, "Benchmark_Resultados");
#endif
    }
}