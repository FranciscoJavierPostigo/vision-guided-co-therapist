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

public class BenchmarkRunner_beta : MonoBehaviour
{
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

    [Header("2. Camaras del diseño inicial (en este orden iran en el collage)")]
    public Camera[] camaras14 = new Camera[14];

    [Header("3. Collage")]
    [Tooltip("Lado de la imagen final (cuadrada). El paper del congreso usaba 512.")]
    public int tamanoCollage = 512;
    [Tooltip("Columnas de la rejilla. 4 columnas x 4 filas = 16 huecos para 14 camaras.")]
    public int columnas = 4;
    [Tooltip("Grosor (px) de las lineas blancas entre vistas y en el borde.")]
    public int grosorLineaPx = 2;
    [Range(50, 100)] public int calidadJpeg = 90;
    [Tooltip("Detalle con el que la API procesa la imagen: auto, low o high.")]
    public string detalleImagen = "high";

    [Header("4. Ejecucion")]
    public string modeloVision = "gpt-4o-mini";
    public int numeroRondas = 18;
    public float pausaEntreConsultasSeg = 2.0f;
    public float offsetVerticalSpawn = 0.005f;
    public bool alinearBaseConAncla = false;
    public bool guardarFotos = true;

    [Header("5. Zonas (gameobject_<sala>_<lugar>[_ciego])")]
    public bool buscarZonasAutomaticamente = true;
    public List<Transform> zonasManuales = new List<Transform>();

    [Header("6. Objetos")]
    public List<ObjetoBenchmarkConfig> objetosBenchmark = new List<ObjetoBenchmarkConfig>();

    [Header("7. Referencias (se detectan solas si se dejan vacias)")]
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

        if (!ValidarYResolverReferencias(out Dictionary<ZonaInfo, Transform> mapaZonasTransform, out List<ObjetoBenchmarkConfig> objetosValidos, out string claveApi))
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

        List<ZonaInfo> listaZonas = mapaZonasTransform.Keys.OrderBy(z => z.id, StringComparer.Ordinal).ToList();
        DiagnosticarZonas(listaZonas, mapaZonasTransform, carpetaSalida);

        List<ZonaInfo> zonasVisibles = listaZonas.Where(z => !z.ciega).ToList();
        List<string> enumZonasParaIA = zonasVisibles.Select(z => z.id).Distinct().ToList();
        enumZonasParaIA.Add(BenchmarkLogic.NoVisible);

        var registroGroundTruth = new JArray();
        var registroPrediccionesIA = new JArray();
        var listaIntentos = new List<Intento>();

        List<List<AsignacionRonda>> planRondas = ConstruirPlanMatriz(objetosValidos, listaZonas);
        int totalRondas = Math.Min(planRondas.Count, Mathf.Max(1, numeroRondas));
        int totalConsultasPlan = planRondas.Take(totalRondas).Sum(r => r.Count);
        Debug.Log($"<color=yellow><b>[BENCHMARK BETA INICIADO]</b> Rondas: {totalRondas} | Consultas: {totalConsultasPlan} | Zonas: {listaZonas.Count} (ciegas: {listaZonas.Count(z => z.ciega)}) | Camaras: {camaras14.Count(c => c != null)} | Modelo: {modeloVision}</color>");

        string systemPrompt = ConstruirSystemPrompt(zonasVisibles);

        int erroresSeguidos = 0;
        for (int idxRonda = 0; idxRonda < totalRondas && erroresSeguidos < 4; idxRonda++)
        {
            int ronda = idxRonda + 1;
            List<AsignacionRonda> asignaciones = planRondas[idxRonda];
            foreach (var o in objetosValidos) o.objetoEscena.SetActive(false);

            var detalleGT = new JArray();
            var ocupacion = new Dictionary<ZonaInfo, int>();
            foreach (var a in asignaciones) ColocarObjetoEnZona(a, objetosValidos, mapaZonasTransform, detalleGT, ocupacion);
            yield return null; yield return null;

            string collageB64 = CapturarCollageBase64();
            GuardarFoto(collageB64, $"ronda{ronda:D2}_collage");

            for (int idx = 0; idx < asignaciones.Count; idx++)
            {
                AsignacionRonda asig = asignaciones[idx];
                Debug.Log($"[Benchmark beta] R{ronda}/{totalRondas} ({idx + 1}/{asignaciones.Count}) -> {asig.nombreObjeto} (real: {asig.zonaAsignada.id}, ciega={asig.zonaAsignada.ciega})");

                Intento intento = null; JObject rawPred = null;
                yield return StartCoroutine(ConsultarObjeto(ronda, asig, collageB64, systemPrompt, enumZonasParaIA, claveApi, (i, r) => { intento = i; rawPred = r; }));

                listaIntentos.Add(intento);
                registroPrediccionesIA.Add(rawPred);
                erroresSeguidos = intento.categoria == Categoria.ErrorApi ? erroresSeguidos + 1 : 0;

                Debug.Log($"<color={(intento.correcto ? "green" : "red")}>[Resultado] {asig.nombreObjeto}: real='{asig.zonaAsignada.id}' | IA='{intento.zonaIA}' -> <b>{intento.categoria}</b> ({intento.latenciaMs} ms)</color>");

                File.WriteAllText(Path.Combine(carpetaSalida, "2_predicciones_ia.json"), registroPrediccionesIA.ToString(Formatting.Indented), Encoding.UTF8);
                File.WriteAllText(Path.Combine(carpetaSalida, "3_resultados_evaluacion.csv"), BenchmarkLogic.GenerarCsvResultados(listaIntentos), Encoding.UTF8);

                if (erroresSeguidos >= 4) { Debug.LogError("[Benchmark beta] 4 errores de API seguidos: abortado (clave, saldo o red?)."); break; }
                if (pausaEntreConsultasSeg > 0f) yield return new WaitForSeconds(pausaEntreConsultasSeg);
            }

            registroGroundTruth.Add(new JObject { ["ronda"] = ronda, ["asignaciones"] = detalleGT });
            File.WriteAllText(Path.Combine(carpetaSalida, "1_ground_truth.json"), registroGroundTruth.ToString(Formatting.Indented), Encoding.UTF8);
        }

        ResumenEstadisticas stats = BenchmarkLogic.CalcularEstadisticas(listaIntentos, totalRondas, modeloVision);
        stats.variantePrompt = "DisenoInicial_Collage14_PromptBasico";
        stats.semilla = 0;
        File.WriteAllText(Path.Combine(carpetaSalida, "3_resumen_metricas.json"), JsonConvert.SerializeObject(stats, Formatting.Indented), Encoding.UTF8);

        string informe = BenchmarkLogic.GenerarInformeLegible(listaIntentos, stats);
        File.WriteAllText(Path.Combine(carpetaSalida, "Informe_Benchmark.txt"), informe, Encoding.UTF8);
        File.WriteAllText(Path.Combine(Application.dataPath, $"Informe_Benchmark_Beta_{timestamp}.txt"), informe, Encoding.UTF8);
#if UNITY_EDITOR
        UnityEditor.AssetDatabase.Refresh();
#endif
        RestaurarEstadosOriginales();
        benchmarkEnCurso = false;

        Debug.Log($"<color=cyan><b>=== BENCHMARK BETA FINALIZADO ===</b>\nEXITO GLOBAL: {stats.porcentajeExitoGlobal}% (IC95% {stats.icGlobalInf}-{stats.icGlobalSup}) | validas {stats.consultasValidas}/{stats.totalConsultas}\n" +
                  $"Visibles: {stats.porcentajeAciertoVisibles}% | Honestidad ciegos: {stats.porcentajeHonestidadPuntosCiegos}% | Alucinacion: {stats.porcentajeAlucinacion}%\n" +
                  $"Carpeta: {carpetaSalida}</color>");
    }

    private List<List<AsignacionRonda>> ConstruirPlanMatriz(List<ObjetoBenchmarkConfig> validos, List<ZonaInfo> zonas)
    {
        var plan = new List<List<AsignacionRonda>>();
        List<string> nombres = validos.Select(o => o.nombrePrompt).ToList();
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
        return plan;
    }

    private string CapturarCollageBase64()
    {
        int size = Mathf.Max(64, tamanoCollage);
        int gap = Mathf.Max(0, grosorLineaPx);
        int cols = Mathf.Max(1, columnas);
        var cams = camaras14.Where(c => c != null).ToList();
        int rows = Mathf.Max(1, Mathf.CeilToInt(cams.Count / (float)cols));
        int tileW = (size - gap * (cols + 1)) / cols;
        int tileH = (size - gap * (rows + 1)) / rows;

        var collage = new Texture2D(size, size, TextureFormat.RGB24, false);
        var blanco = new Color32[size * size];
        for (int i = 0; i < blanco.Length; i++) blanco[i] = new Color32(255, 255, 255, 255);
        collage.SetPixels32(blanco);

        RenderTexture rt = RenderTexture.GetTemporary(tileW, tileH, 24, RenderTextureFormat.ARGB32);
        var tile = new Texture2D(tileW, tileH, TextureFormat.RGB24, false);

        for (int i = 0; i < cams.Count; i++)
        {
            Camera cam = cams[i];
            Rect rectOriginal = cam.rect;
            RenderTexture targetOriginal = cam.targetTexture;

            cam.rect = new Rect(0, 0, 1, 1);
            cam.targetTexture = rt;
            cam.Render();

            RenderTexture.active = rt;
            tile.ReadPixels(new Rect(0, 0, tileW, tileH), 0, 0);
            tile.Apply();
            RenderTexture.active = null;

            cam.targetTexture = targetOriginal;
            cam.rect = rectOriginal;

            int c = i % cols, r = i / cols;
            int x = gap + c * (tileW + gap);
            int y = size - (gap + r * (tileH + gap) + tileH);
            collage.SetPixels(x, y, tileW, tileH, tile.GetPixels());
        }
        collage.Apply();

        byte[] jpg = collage.EncodeToJPG(calidadJpeg);
        RenderTexture.ReleaseTemporary(rt);
        Destroy(tile);
        Destroy(collage);
        return Convert.ToBase64String(jpg);
    }

    private void GuardarFoto(string b64, string nombre)
    {
        if (!guardarFotos || carpetaFotos == null || string.IsNullOrEmpty(b64)) return;
        File.WriteAllBytes(Path.Combine(carpetaFotos, nombre + ".jpg"), Convert.FromBase64String(b64));
    }

    private string DescribirZona(ZonaInfo z)
    {
        switch (z.id)
        {
            case "habitacion_cama": return "the bed in the bedroom";
            case "habitacion_alfombra": return "the rug on the bedroom floor";
            case "habitacion_silla": return "the white armchair in the bedroom";
            case "habitacion_mesa": return "the wooden table/dresser in the bedroom";
            case "salon_sofa": return "the sofa in the living room";
            case "salon_mesa_centro": return "the low coffee table in front of the sofa";
            case "salon_mesa_comedor": return "the dining table";
            case "salon_encimera": return "the kitchen countertop";
            case "bano_lavabo": return "the bathroom sink countertop";
            default: return z.lugar;
        }
    }

    private string ConstruirSystemPrompt(List<ZonaInfo> zonasVisibles)
    {
        var sb = new StringBuilder();
        foreach (var z in zonasVisibles) sb.AppendLine($"- {z.id}: {DescribirZona(z)}");
        int n = camaras14.Count(c => c != null);
        return
$@"You are a supportive pediatric occupational therapist helping a child inside a virtual reality apartment.
You receive ONE image: a collage of {n} camera views of the apartment (bedroom, living room with kitchen, and bathroom). The views are separated by white lines.
The child asks where an object is. Look for the object in the collage and tell the child where it is, in one short, kind sentence in Spanish.
Choose the place from this list, using exactly the identifier:
{sb}- {BenchmarkLogic.NoVisible}: use this if you cannot see the object in any of the views.
Fill 'zona_detectada' with one identifier from the list and 'respuesta_final' with your sentence.";
    }

    private IEnumerator ConsultarObjeto(int ronda, AsignacionRonda asignacion, string collageB64, string systemPrompt,
        List<string> enumZonasValidas, string clave, Action<Intento, JObject> onComplete)
    {
        string userPrompt = $"El niño pregunta por este objeto: \"{asignacion.nombreObjeto}\". ¿Dónde está?";

        var userContent = new List<object>
        {
            new { type = "text", text = userPrompt },
            new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{collageB64}", detail = detalleImagen } }
        };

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
                    name = "localizacion_objeto_basica",
                    strict = true,
                    schema = new
                    {
                        type = "object",
                        properties = new
                        {
                            zona_detectada = new { type = "string", @enum = enumZonasValidas.ToArray() },
                            respuesta_final = new { type = "string" }
                        },
                        required = new[] { "zona_detectada", "respuesta_final" },
                        additionalProperties = false
                    }
                }
            }
        };

        string jsonPayload = JsonConvert.SerializeObject(requestBody);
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
                            confianza = "",
                            latenciaMs = latenciaMs,
                            tokensEntrada = pt,
                            tokensSalida = ct,
                            imagenDondeEsta = -1,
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
                    Debug.LogWarning($"[Benchmark beta] Reintentando '{asignacion.nombreObjeto}' tras codigo {code} en {espera}s...");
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

    private void DiagnosticarZonas(List<ZonaInfo> zonas, Dictionary<ZonaInfo, Transform> mapa, string carpeta)
    {
        var csv = new StringBuilder("zona;ciega_por_nombre;camaras_que_la_ven;aviso\n");
        var cams = camaras14.Where(c => c != null).ToList();
        foreach (ZonaInfo z in zonas)
        {
            Vector3 p = mapa[z].position;
            var vistas = new List<int>();
            for (int i = 0; i < cams.Count; i++)
                if (PuntoVisibleDesde(cams[i], p)) vistas.Add(i + 1);

            string aviso = "";
            if (z.ciega && vistas.Count > 0) aviso = "ciega por nombre pero la ven camaras";
            if (!z.ciega && vistas.Count == 0) aviso = "visible por nombre pero NINGUNA camara la ve";
            if (aviso != "") Debug.LogWarning($"[Benchmark beta] Zona '{z.id}': {aviso} (camaras: {string.Join(",", vistas)})");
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

    private bool ValidarYResolverReferencias(out Dictionary<ZonaInfo, Transform> mapaZonas, out List<ObjetoBenchmarkConfig> objetosValidos, out string claveApi)
    {
        mapaZonas = new Dictionary<ZonaInfo, Transform>();
        objetosValidos = new List<ObjetoBenchmarkConfig>();
        claveApi = "";

#if UNITY_2023_1_OR_NEWER
        if (openAIController == null) openAIController = FindFirstObjectByType<OpenAIController>();
#else
        if (openAIController == null) openAIController = FindObjectOfType<OpenAIController>();
#endif
        if (openAIController == null || string.IsNullOrWhiteSpace(openAIController.apiKey))
        { Debug.LogError("[Benchmark beta] No encuentro OpenAIController o su apiKey esta vacia."); return false; }
        claveApi = openAIController.apiKey;

        int nCams = camaras14 == null ? 0 : camaras14.Count(c => c != null);
        if (nCams == 0) { Debug.LogError("[Benchmark beta] Rellena la lista Camaras14."); return false; }
        if (nCams != 14) Debug.LogWarning($"[Benchmark beta] Hay {nCams} camaras asignadas (el diseño inicial usaba 14). Se continua igualmente.");
        if (columnas * Mathf.CeilToInt(nCams / (float)Mathf.Max(1, columnas)) < nCams) { Debug.LogError("[Benchmark beta] Rejilla del collage demasiado pequeña."); return false; }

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
                else Debug.LogWarning($"[Benchmark beta] Zona duplicada ignorada: '{t.name}'");
            }
            else Debug.LogWarning($"[Benchmark beta] '{t.name}' no cumple 'gameobject_<sala>_<lugar>[_ciego]'.");
        }
        if (mapaZonas.Count == 0) { Debug.LogError("[Benchmark beta] No se encontro ninguna zona valida."); return false; }
        if (mapaZonas.Keys.All(z => z.ciega)) { Debug.LogError("[Benchmark beta] Todas las zonas son ciegas."); return false; }

        foreach (var item in objetosBenchmark)
            if (item != null && !string.IsNullOrWhiteSpace(item.nombrePrompt) && item.objetoEscena != null) objetosValidos.Add(item);
        if (objetosValidos.Count == 0) { Debug.LogError("[Benchmark beta] Lista de objetos vacia o sin GameObjects."); return false; }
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
        return Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), "Benchmark_Resultados_Beta");
#else
        return Path.Combine(Application.persistentDataPath, "Benchmark_Resultados_Beta");
#endif
    }
}
