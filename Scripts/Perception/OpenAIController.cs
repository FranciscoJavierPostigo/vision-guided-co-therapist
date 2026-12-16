using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public class OpenAIController : MonoBehaviour
{
    [Header("Configuración de OpenAI")]
    [Tooltip("Clave de OpenAI, se pega en el Inspector")]
    public string apiKey = "";

    private const string VERSION_PROMPT = "v8_benchmark_final";
    private const string MODELO_VISION = "gpt-6-luna";

    private string sessionId;

    private static readonly string[] ZONAS_VALIDAS =
    {
        "habitacion_cama", "habitacion_alfombra", "habitacion_silla", "habitacion_mesa",
        "salon_sofa", "salon_mesa_centro", "salon_mesa_comedor", "salon_encimera",
        "bano_lavabo", "no_visible"
    };

    private void Awake()
    {
        sessionId = System.Guid.NewGuid().ToString();
        Debug.Log("Sesión de prueba iniciada: " + sessionId);
    }

    public IEnumerator TranscribeAudio(AudioClip audioClip, System.Action<string> onTranscriptionComplete)
    {
        if (audioClip == null || audioClip.length < 0.5f)
        {
            onTranscriptionComplete?.Invoke("No te he escuchado bien. ¿Puedes repetirlo?");
            yield break;
        }

        byte[] audioBytes = EncodeToWAV(audioClip);
        WWWForm form = new WWWForm();
        form.AddBinaryData("file", audioBytes, "audio.wav", "audio/wav");
        form.AddField("model", "whisper-1");

        using (UnityWebRequest www = UnityWebRequest.Post("https://api.openai.com/v1/audio/transcriptions", form))
        {
            www.SetRequestHeader("Authorization", "Bearer " + apiKey);
            yield return www.SendWebRequest();

            if (www.result == UnityWebRequest.Result.Success)
            {
                try
                {
                    string textoTranscrito = ExtractTextFromJson(www.downloadHandler.text, "\"text\":");
                    if (string.IsNullOrWhiteSpace(textoTranscrito))
                        onTranscriptionComplete?.Invoke("No te he entendido bien. ¿Puedes repetirlo?");
                    else
                        onTranscriptionComplete?.Invoke(textoTranscrito);
                }
                catch
                {
                    onTranscriptionComplete?.Invoke("Error al entender el mensaje.");
                }
            }
            else
            {
                Debug.LogError("Error en Whisper: " + www.error);
                onTranscriptionComplete?.Invoke("Ha fallado el micrófono. Inténtalo de nuevo.");
            }
        }
    }

    public IEnumerator AskVisionModel(string textoUsuario, List<string> base64Images, string ubicacion, System.Action<string> onResponseComplete)
    {
        if (textoUsuario.Contains("No te he escuchado") || textoUsuario.Contains("Ha fallado") || textoUsuario.Contains("Error al"))
        {
            onResponseComplete?.Invoke(textoUsuario);
            yield break;
        }

        string promptSistema = $@"You are the spatial-vision cognitive engine of a Virtual Reality Occupational Therapy assistant for pediatric patients with ASD/ADHD.
You receive 7 synchronized exocentric RGB photographs (Images 1 to 7) of a 3-room virtual apartment (habitacion, salon, bano) captured from fixed security-style cameras.
The patient is speaking from: {ubicacion}
Patient request (transcribed speech): {textoUsuario}
Work out which object the patient is asking about and locate it.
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

4. TARGET OBJECT DESCRIPTORS:
- 'libro amarillo': yellow hardcover book (LARGE flat rectangular prism ~22 cm—about 3x larger than a bar of soap—with spine, white label, and thick white page edges)
- 'libro verde': green hardcover book (LARGE flat rectangular prism ~22 cm—about 3x larger than a bar of soap or tomato slice—with spine, white cover/spine label, and thick white page edges; NEVER confuse a small ~8 cm bar of soap 'jabon verde' on 'salon_encimera' or 'salon_mesa_centro' with a book)
- 'libro rojo': red hardcover book (LARGE flat rectangular prism ~22 cm with spine, white label, and thick white page edges)
- 'pelota roja de rayas': small predominantly RED striped ball (3D round sphere ~7-8 cm whose main body color is RED with thin white/light stripes; stripes can look faint depending on angle, NO stem; NOT 'pelota blanca de rayas' which is mostly white, and NOT the completely flat 2D tomato slices on 'salon_encimera')
- 'pelota blanca de rayas': small predominantly WHITE/CREAM striped ball (3D round sphere ~7-8 cm whose main body color is WHITE with thin red/colored stripes; NEVER confuse this mostly-white ball with 'pelota roja de rayas')
- 'pelota de tenis verde': green tennis ball (small uniform bright lime/neon yellow-green sphere ~6.5 cm with matte fuzzy finish; note that in distant views its white seam is too small to resolve, so accept a bright yellow-green round sphere even without visible seam lines; NO stem, NOT a darker leaf-green glossy apple, and NOT a flat bar of soap)
- 'manzana roja': crimson-red apple (organic glossy deep-red fruit ~8 cm with top indentation and tiny brown stem, NO stripes; strictly crimson RED, never orange; NOT the striped red ball)
- 'manzana verde': green apple (smooth glossy darker medium/leaf-green organic fruit ~8 cm with top indentation and tiny brown stem; NEVER confuse a bright lime/yellow-green tennis ball on ANY surface—including 'habitacion_silla', 'habitacion_cama', or 'salon_mesa_comedor'—with a green apple; if no darker leaf-green apple body with stem/indentation is visible, return 'no_visible')
- 'naranja': orange citrus fruit (round tangerine-orange sphere ~8 cm with a tiny green leaf/stem nub on top; NOT the big basketball, NEVER an apple)
- 'botella de agua roja': red plastic water bottle (TALL slender cylindrical bottle ~20 cm tall, ~3x taller than wide, with tapered shoulders, narrow bottleneck and screw cap; NOT a short squat soda can)
- 'botella de agua azul': blue translucent plastic water bottle (tall slim straight cylinder ~20 cm with narrow bottleneck and cap, NO side handle and NO spout; NEVER confuse a bulky watering can on 'salon_mesa_comedor' or the fixed soap dispenser on 'bano_lavabo' with a water bottle)
- 'lata roja': red aluminum soda can (SHORT squat bright crimson-red metallic cylinder ~12 cm tall—height is LESS than twice its width—with flat silver top/bottom rims and NO bottleneck or cap; NEVER confuse the taller 'botella de agua roja' ~20 cm with tapered neck, or the small stationary dark-burgundy/purple cup/jar on 'salon_encimera', with 'lata roja')
- 'regadera azul': blue plastic watering can (bulky wide-bodied gardening container ~25-30 cm with a large curved side carrying handle and a long thin diagonal pouring spout; on 'habitacion_cama' it lies on its side showing its wide body and handle/spout—do NOT mistake it for a slim cylindrical bottle, and do NOT confuse 'pistola nerf' or the fixed soap dispenser on 'bano_lavabo' with a watering can)
- 'mando televisor': TV remote control (thin flat solid dark-charcoal/black rectangular handheld bar ~18 cm lying distinctly on top of a surface such as 'salon_encimera' in Image 6 or bedroom surfaces; NEVER confuse dark shadows/folds on the grey bedspread of 'habitacion_cama' or the square black vinyl turntable and its stationary dark base/edge on 'habitacion_mesa' with the remote)
- 'encendedor azul': blue long-reach kitchen/utility gas lighter (~22 cm long total): flat rectangular blue plastic handle body with an open D-shaped finger-loop trigger cutout near the upper part of the handle, a small dark trigger button, and a long thin straight dark-blue/black metal ignition wand/nozzle extending forward to a dark/black tip; NOT a bulky watering can, NOT a chunky Nerf pistol, and NOT the blue avatar's detached floating hands
- 'pistola nerf': light-blue Nerf toy dart blaster (chunky toy gun ~25-30 cm with a straight thick barrel, angled pistol grip and closed trigger guard; distinct from 'regadera azul' which has a bulky tank and long thin diagonal spout, and NEVER the blue avatar's detached floating hands)
- 'balon de baloncesto': basketball (large orange sphere ~24 cm with black rib seams)
- 'jabon verde': green bar of soap (SMALL flat rectangular/oval solid bright-green bar ~8 cm with smooth edges and NO white page edges or book label, resting flat on a surface such as 'habitacion_alfombra', 'salon_mesa_centro', 'salon_mesa_comedor', or 'salon_encimera'; NEVER identify the irregular stationary green lettuce/vegetable props on 'salon_encimera' as 'jabon verde', and NOT a round ball or large ~22 cm book)

5. OUTPUT RULES:
- Rule A (Identification): Set 'objeto_encontrado': true and 'es_visibilidad_completa': true when AT LEAST ONE image shows a candidate whose 3D silhouette, structural parts, surface and real-world scale genuinely match the requested object resting openly on a valid surface, AND no other object on the list or stationary prop explains that candidate better.
- Rule B (Partial pixels): If the object is only a few ambiguous pixels behind/under/above furniture, set 'es_visibilidad_completa': false, 'objeto_encontrado': false, 'zona_detectada': 'no_visible'.
- Rule B2 (Shape-over-color veto): Matching color alone is NEVER enough. In 'verificacion_forma_y_escala', explicitly verify the candidate's 3D shape, parts (handle, nozzle, stem, pages, stripes, seams, metallic rims) and real-world scale (~8 cm vs ~12 cm vs ~22 cm) against the requested object. If another listed object or stationary prop matches the candidate better, name it and reject the candidate.
- Rule C (No candidate / Different object): If NO image shows a candidate satisfying Rule A, or the visible object is actually a DIFFERENT item from the list or a stationary environment prop, or only a few ambiguous pixels peek from behind/under furniture, return 'objeto_encontrado': false, 'es_visibilidad_completa': false, 'zona_detectada': 'no_visible', 'imagen_donde_esta': null, 'ubicacion_relativa': null, 'confianza': 'baja'. In that case 'respuesta_final' must say, in the patient's language, that you cannot see the object in any of the cameras, and invite the patient to look around.
- Rule D (Enum): 'zona_detectada' MUST be one of: [{string.Join(", ", ZONAS_VALIDAS)}].
- Rule E (Patient-facing answer): 'respuesta_final' is spoken aloud to the child. First say the specific piece of furniture or place where the object is (e.g. 'sobre la cama'). THEN, ONLY if the blue avatar is clearly visible near it, add naturally where it is relative to the child (e.g. 'justo detrás de ti'). Then tell the child the action to perform with the object and finish with encouragement. Answer in the language the patient used (English or Spanish). Plain flowing paragraph for text-to-speech: NO bullets, dashes, line breaks, colons or semicolons. ABSOLUTE MAXIMUM: 50 words.";

        var userContent = new List<object>
        {
            new { type = "text", text = textoUsuario }
        };

        foreach (string b64 in base64Images)
        {
            userContent.Add(new
            {
                type = "image_url",
                image_url = new { url = $"data:image/jpeg;base64,{b64}", detail = "high" }
            });
        }

        var requestBody = new
        {
            model = MODELO_VISION,
            messages = new object[]
            {
                new { role = "system", content = (object)promptSistema },
                new { role = "user", content = (object)userContent }
            },
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "localizacion_objeto",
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
                            zona_detectada = new { type = "string", @enum = ZONAS_VALIDAS },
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

        using (UnityWebRequest www = new UnityWebRequest("https://api.openai.com/v1/chat/completions", "POST"))
        {
            byte[] bodyRaw = System.Text.Encoding.UTF8.GetBytes(jsonPayload);
            www.uploadHandler = new UploadHandlerRaw(bodyRaw);
            www.downloadHandler = new DownloadHandlerBuffer();
            www.SetRequestHeader("Content-Type", "application/json");
            www.SetRequestHeader("Authorization", "Bearer " + apiKey);

            www.timeout = 45;

            System.Diagnostics.Stopwatch cronometro = System.Diagnostics.Stopwatch.StartNew();

            yield return www.SendWebRequest();

            cronometro.Stop();
            long latenciaMs = cronometro.ElapsedMilliseconds;

            if (www.result == UnityWebRequest.Result.Success)
            {
                try
                {
                    JObject jsonResponse = JObject.Parse(www.downloadHandler.text);
                    string rawJsonContent = (string)jsonResponse["choices"][0]["message"]["content"];

                    JObject parsedData = JObject.Parse(rawJsonContent);
                    string respuestaFinal = (string)parsedData["respuesta_final"];
                    string zonaDetectada = (string)parsedData["zona_detectada"];

                    Debug.Log("Zona detectada: " + (zonaDetectada ?? "ninguna") + " | Latencia: " + latenciaMs + "ms");

                    LogInteraccion(textoUsuario, ubicacion, latenciaMs, exito: true, respuestaModelo: parsedData, errorMsg: null);

                    onResponseComplete?.Invoke(respuestaFinal);
                }
                catch (System.Exception ex)
                {
                    string errorInterno = "Error al parsear JSON: " + ex.Message;
                    Debug.LogError(errorInterno);
                    LogInteraccion(textoUsuario, ubicacion, latenciaMs, exito: false, respuestaModelo: null, errorMsg: errorInterno);
                    onResponseComplete?.Invoke("He visto la sala, pero me he hecho un lío al pensar. ¿Me lo preguntas otra vez?");
                }
            }
            else
            {
                long responseCode = www.responseCode;
                string logError = $"Error en GPT-6 Vision (Código {responseCode}): {www.error}\n{www.downloadHandler.text}";
                Debug.LogError(logError);

                LogInteraccion(textoUsuario, ubicacion, latenciaMs, exito: false, respuestaModelo: null, errorMsg: logError);

                if (responseCode == 429)
                {
                    onResponseComplete?.Invoke("Estás preguntando muy rápido. Por favor, espera un momentito antes de volver a preguntar.");
                }
                else
                {
                    onResponseComplete?.Invoke("Ha ocurrido un error al procesar las imágenes. Por favor, inténtalo de nuevo.");
                }
            }
        }
    }

    public IEnumerator TextToSpeech(string textoIA, System.Action<AudioClip> onAudioComplete)
    {
        string jsonPayload = $@"{{
            ""model"": ""tts-1"",
            ""input"": ""{textoIA}"",
            ""voice"": ""alloy"",
            ""response_format"": ""mp3""
        }}";

        using (UnityWebRequest www = new UnityWebRequest("https://api.openai.com/v1/audio/speech", "POST"))
        {
            byte[] bodyRaw = System.Text.Encoding.UTF8.GetBytes(jsonPayload);
            www.uploadHandler = new UploadHandlerRaw(bodyRaw);
            www.downloadHandler = new DownloadHandlerAudioClip("https://api.openai.com/v1/audio/speech", AudioType.MPEG);
            www.SetRequestHeader("Content-Type", "application/json");
            www.SetRequestHeader("Authorization", "Bearer " + apiKey);

            yield return www.SendWebRequest();

            if (www.result == UnityWebRequest.Result.Success)
            {
                AudioClip clip = DownloadHandlerAudioClip.GetContent(www);
                onAudioComplete?.Invoke(clip);
            }
            else
            {
                Debug.LogError("Error en Text-to-Speech: " + www.error);
                onAudioComplete?.Invoke(null);
            }
        }
    }

    private string ExtractTextFromJson(string json, string searchKey)
    {
        int startIndex = json.IndexOf(searchKey);
        if (startIndex == -1) return "";

        startIndex += searchKey.Length;
        int startQuote = json.IndexOf("\"", startIndex) + 1;

        int endQuote = startQuote;
        while (endQuote < json.Length)
        {
            endQuote = json.IndexOf("\"", endQuote);
            if (json[endQuote - 1] != '\\') break;
            endQuote++;
        }

        if (startQuote > 0 && endQuote > startQuote)
        {
            string extracted = json.Substring(startQuote, endQuote - startQuote);
            return extracted.Replace("\\n", "\n").Replace("\\\"", "\"");
        }
        return "";
    }

    private void LogInteraccion(string pregunta, string ubicacion, long latenciaMs, bool exito, JObject respuestaModelo, string errorMsg)
    {
        string carpetaDestino;
#if UNITY_EDITOR
        carpetaDestino = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
#else
        carpetaDestino = Application.persistentDataPath;
#endif

        string ruta = Path.Combine(carpetaDestino, "log_investigacion.jsonl");

        JObject entrada = new JObject();
        entrada["fecha"] = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        entrada["session_id"] = sessionId;
        entrada["version_prompt"] = VERSION_PROMPT;
        entrada["modelo"] = MODELO_VISION;
        entrada["latencia_ms"] = latenciaMs;
        entrada["exito"] = exito;
        entrada["ubicacion_paciente"] = ubicacion;
        entrada["pregunta"] = pregunta;
        entrada["respuesta_completa"] = respuestaModelo;
        entrada["error"] = errorMsg;

        string linea = entrada.ToString(Formatting.None) + "\n";
        File.AppendAllText(ruta, linea);
    }

    private byte[] EncodeToWAV(AudioClip clip)
    {
        float[] samples = new float[clip.samples * clip.channels];
        clip.GetData(samples, 0);

        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream))
        {
            writer.Write("RIFF".ToCharArray());
            writer.Write(36 + samples.Length * 2);
            writer.Write("WAVE".ToCharArray());
            writer.Write("fmt ".ToCharArray());
            writer.Write(16);
            writer.Write((ushort)1);
            writer.Write((ushort)clip.channels);
            writer.Write(clip.frequency);
            writer.Write(clip.frequency * clip.channels * 2);
            writer.Write((ushort)(clip.channels * 2));
            writer.Write((ushort)16);
            writer.Write("data".ToCharArray());
            writer.Write(samples.Length * 2);

            int intData;
            foreach (float sample in samples)
            {
                intData = (int)(sample * 32767f);
                if (intData > 32767) intData = 32767;
                if (intData < -32768) intData = -32768;
                writer.Write((short)intData);
            }
            return stream.ToArray();
        }
    }
}