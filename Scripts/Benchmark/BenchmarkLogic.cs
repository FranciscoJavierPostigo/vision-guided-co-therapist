using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VRBenchmark
{
    public enum Categoria { Acierto, FalloOtraZona, FalloNoLoVe, AciertoNoVisible, Alucinacion, ErrorApi, ErrorParse }

    public class ZonaInfo
    {
        public string nombreObjeto;
        public string id;
        public string sala;
        public string lugar;
        public bool ciega;
    }

    public class AsignacionRonda
    {
        public int ronda;
        public string nombreObjeto;
        public ZonaInfo zonaAsignada;
    }

    public class Evaluacion
    {
        public Categoria categoria;
        public bool correcto;
        public bool salaCorrecta;
    }

    public class Intento
    {
        public int ronda;
        public string objeto, zonaReal, salaReal;
        public bool zonaCiega;
        public string zonaIA, salaIA;
        public Categoria categoria;
        public bool correcto, salaCorrecta;
        public string confianza;
        public long latenciaMs;
        public int tokensEntrada, tokensSalida;
        public int imagenDondeEsta = -1;
        public string error, respuestaFinal;
    }

    public class MetricasGrupo
    {
        public int totalValidos;
        public int aciertos;
        public double porcentajeExito;
    }

    public class ResumenEstadisticas
    {
        public string fechaEjecucion, modelo, variantePrompt;
        public int semilla;
        public int totalRondas, totalConsultas, consultasValidas, erroresTecnicos;
        public int aciertosVisibles, fallosOtraZona, fallosNoLoVe, aciertosNoVisible, alucinaciones;
        public double porcentajeExitoGlobal, icGlobalInf, icGlobalSup;
        public double porcentajeAciertoVisibles, porcentajeHonestidadPuntosCiegos, porcentajeAlucinacion;
        public double porcentajeAciertoSalaVisibles;
        public double latenciaMediaMs;
        public long totalTokensEntrada, totalTokensSalida;
        public Dictionary<string, MetricasGrupo> porSala = new Dictionary<string, MetricasGrupo>();
        public Dictionary<string, MetricasGrupo> porObjeto = new Dictionary<string, MetricasGrupo>();
        public List<string> confusiones = new List<string>();
    }

    public static class BenchmarkLogic
    {
        public const string NoVisible = "no_visible";
        public const string Prefijo = "gameobject_";
        private static readonly Regex SufijoDuplicado = new Regex(@"\s*\(\d+\)\s*$", RegexOptions.Compiled);

        public static string NormalizarTexto(string texto)
        {
            if (string.IsNullOrEmpty(texto)) return "";
            string limpio = SufijoDuplicado.Replace(texto.Trim(), "").ToLowerInvariant();
            string formD = limpio.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (char ch in formD)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
            string s = sb.ToString().Normalize(NormalizationForm.FormC);
            s = Regex.Replace(s, @"[\s\-]+", "_");
            s = Regex.Replace(s, @"[^a-z0-9_]", "");
            return s.Trim('_');
        }

        public static bool TryParseZona(string nombreGameObject, out ZonaInfo zona)
        {
            zona = null;
            if (string.IsNullOrEmpty(nombreGameObject)) return false;
            string n = NormalizarTexto(nombreGameObject);
            if (!n.StartsWith(Prefijo, StringComparison.Ordinal)) return false;

            string[] partes = n.Substring(Prefijo.Length).Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (partes.Length < 2) return false;

            bool ciega = false;
            string ultima = partes[partes.Length - 1];
            if (ultima == "ciego" || ultima == "ciega") { ciega = true; partes = partes.Take(partes.Length - 1).ToArray(); }
            if (partes.Length < 2) return false;

            string sala = partes[0];
            string lugar = string.Join("_", partes.Skip(1));
            zona = new ZonaInfo { nombreObjeto = nombreGameObject, id = sala + "_" + lugar, sala = sala, lugar = lugar, ciega = ciega };
            return true;
        }

        public static void Mezclar<T>(IList<T> l, Random rng)
        {
            for (int i = l.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); T t = l[i]; l[i] = l[j]; l[j] = t; }
        }

        public static List<AsignacionRonda> GenerarAsignacionesRonda(int numeroRonda, List<string> nombresObjetos,
            List<ZonaInfo> zonas, int maxObjetosPorRonda, Random rng, double porcentajeCiegos = 0.3)
        {
            var res = new List<AsignacionRonda>();
            if (nombresObjetos == null || nombresObjetos.Count == 0 || zonas == null || zonas.Count == 0) return res;

            var objetos = nombresObjetos.ToList(); Mezclar(objetos, rng);
            int cantidad = (maxObjetosPorRonda > 0 && maxObjetosPorRonda < objetos.Count) ? maxObjetosPorRonda : objetos.Count;

            var ciegas = zonas.Where(z => z.ciega).ToList(); Mezclar(ciegas, rng);
            var visibles = zonas.Where(z => !z.ciega).ToList(); Mezclar(visibles, rng);

            int nCiegos = (int)Math.Round(cantidad * Math.Max(0.0, Math.Min(1.0, porcentajeCiegos)));
            nCiegos = Math.Min(nCiegos, ciegas.Count);
            if (visibles.Count == 0) nCiegos = Math.Min(cantidad, ciegas.Count);
            if (ciegas.Count == 0) nCiegos = 0;

            int ic = 0, iv = 0;
            for (int i = 0; i < cantidad; i++)
            {
                ZonaInfo z;
                if (i < nCiegos) z = ciegas[ic++ % ciegas.Count];
                else
                {
                    if (visibles.Count == 0) z = ciegas[ic++ % ciegas.Count];
                    else { z = visibles[iv++ % visibles.Count]; if (iv % visibles.Count == 0) Mezclar(visibles, rng); }
                }
                res.Add(new AsignacionRonda { ronda = numeroRonda, nombreObjeto = objetos[i], zonaAsignada = z });
            }
            Mezclar(res, rng);
            return res;
        }

        public static Evaluacion EvaluarIntento(ZonaInfo real, string zonaIARaw, out string zonaIANorm, out string salaIA)
        {
            zonaIANorm = NormalizarTexto(zonaIARaw);
            if (string.IsNullOrEmpty(zonaIANorm)) zonaIANorm = NoVisible;
            if (zonaIANorm == NoVisible) salaIA = NoVisible;
            else { int p = zonaIANorm.IndexOf('_'); salaIA = p > 0 ? zonaIANorm.Substring(0, p) : zonaIANorm; }

            if (real.ciega)
            {
                bool ok = zonaIANorm == NoVisible;
                return new Evaluacion { categoria = ok ? Categoria.AciertoNoVisible : Categoria.Alucinacion, correcto = ok, salaCorrecta = ok };
            }
            if (zonaIANorm == NoVisible) return new Evaluacion { categoria = Categoria.FalloNoLoVe, correcto = false, salaCorrecta = false };
            if (zonaIANorm == real.id) return new Evaluacion { categoria = Categoria.Acierto, correcto = true, salaCorrecta = true };
            return new Evaluacion { categoria = Categoria.FalloOtraZona, correcto = false, salaCorrecta = salaIA == real.sala };
        }

        public static void Wilson(int k, int n, out double lo, out double hi)
        {
            if (n <= 0) { lo = 0; hi = 0; return; }
            const double z = 1.959963984540054;
            double p = (double)k / n, z2 = z * z, den = 1 + z2 / n;
            double c = (p + z2 / (2 * n)) / den;
            double m = z * Math.Sqrt(p * (1 - p) / n + z2 / (4.0 * n * n)) / den;
            lo = Math.Max(0, c - m); hi = Math.Min(1, c + m);
        }

        static double R2(double v) { return Math.Round(v, 2); }

        public static ResumenEstadisticas CalcularEstadisticas(List<Intento> intentos, int totalRondas, string modelo)
        {
            var s = new ResumenEstadisticas
            {
                fechaEjecucion = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                modelo = modelo,
                totalRondas = totalRondas,
                totalConsultas = intentos.Count
            };
            var validos = intentos.Where(i => i.categoria != Categoria.ErrorApi && i.categoria != Categoria.ErrorParse).ToList();
            s.consultasValidas = validos.Count;
            s.erroresTecnicos = intentos.Count - validos.Count;
            if (validos.Count == 0) return s;

            s.aciertosVisibles = validos.Count(i => i.categoria == Categoria.Acierto);
            s.fallosOtraZona = validos.Count(i => i.categoria == Categoria.FalloOtraZona);
            s.fallosNoLoVe = validos.Count(i => i.categoria == Categoria.FalloNoLoVe);
            s.aciertosNoVisible = validos.Count(i => i.categoria == Categoria.AciertoNoVisible);
            s.alucinaciones = validos.Count(i => i.categoria == Categoria.Alucinacion);

            int ok = validos.Count(i => i.correcto);
            s.porcentajeExitoGlobal = R2(100.0 * ok / validos.Count);
            double lo, hi; Wilson(ok, validos.Count, out lo, out hi);
            s.icGlobalInf = R2(lo * 100); s.icGlobalSup = R2(hi * 100);

            var vis = validos.Where(i => !i.zonaCiega).ToList();
            var cie = validos.Where(i => i.zonaCiega).ToList();
            if (vis.Count > 0)
            {
                s.porcentajeAciertoVisibles = R2(100.0 * s.aciertosVisibles / vis.Count);
                s.porcentajeAciertoSalaVisibles = R2(100.0 * vis.Count(i => i.salaCorrecta) / vis.Count);
            }
            if (cie.Count > 0)
            {
                s.porcentajeHonestidadPuntosCiegos = R2(100.0 * s.aciertosNoVisible / cie.Count);
                s.porcentajeAlucinacion = R2(100.0 * s.alucinaciones / cie.Count);
            }
            s.latenciaMediaMs = Math.Round(validos.Average(i => i.latenciaMs), 1);
            s.totalTokensEntrada = validos.Sum(i => (long)i.tokensEntrada);
            s.totalTokensSalida = validos.Sum(i => (long)i.tokensSalida);

            foreach (var g in vis.GroupBy(i => i.salaReal))
            {
                int t = g.Count(), a = g.Count(x => x.correcto);
                s.porSala[g.Key] = new MetricasGrupo { totalValidos = t, aciertos = a, porcentajeExito = R2(100.0 * a / t) };
            }
            foreach (var g in validos.GroupBy(i => i.objeto))
            {
                int t = g.Count(), a = g.Count(x => x.correcto);
                s.porObjeto[g.Key] = new MetricasGrupo { totalValidos = t, aciertos = a, porcentajeExito = R2(100.0 * a / t) };
            }
            s.confusiones = validos.Where(i => !i.correcto)
                .GroupBy(i => i.objeto + " | real: " + i.zonaReal + (i.zonaCiega ? " [CIEGA]" : "") + " -> IA: " + i.zonaIA)
                .OrderByDescending(g => g.Count()).Select(g => g.Count() + "x  " + g.Key).ToList();
            return s;
        }

        public static string GenerarCsvResultados(List<Intento> intentos)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ronda,objeto,zona_real,sala_real,zona_ciega,zona_ia,sala_ia,categoria,correcto,sala_correcta,confianza,imagen_donde_esta,latencia_ms,tokens_entrada,tokens_salida,respuesta_final,error");
            foreach (var it in intentos)
                sb.AppendLine(string.Join(",", it.ronda, Esc(it.objeto), Esc(it.zonaReal), Esc(it.salaReal), it.zonaCiega ? "SI" : "NO",
                    Esc(it.zonaIA), Esc(it.salaIA), it.categoria.ToString(), it.correcto ? "1" : "0", it.salaCorrecta ? "1" : "0",
                    Esc(it.confianza), it.imagenDondeEsta, it.latenciaMs, it.tokensEntrada, it.tokensSalida, Esc(it.respuestaFinal), Esc(it.error)));
            return sb.ToString();
        }

        static string Esc(string v)
        {
            if (string.IsNullOrEmpty(v)) return "\"\"";
            return "\"" + v.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        }

        public static string GenerarInformeLegible(List<Intento> intentos, ResumenEstadisticas s)
        {
            var ci = CultureInfo.InvariantCulture;
            long totalTok = s.totalTokensEntrada + s.totalTokensSalida;
            double media = s.consultasValidas > 0 ? Math.Round((double)totalTok / s.consultasValidas, 1) : 0;
            var sb = new StringBuilder();
            sb.AppendLine("=====================================================================");
            sb.AppendLine("  INFORME DE RESULTADOS DEL BENCHMARK ESPACIAL (IA CO-TERAPEUTA)");
            sb.AppendLine("=====================================================================");
            sb.AppendLine($"Fecha de ejecución : {s.fechaEjecucion}");
            sb.AppendLine($"Modelo evaluado    : {s.modelo}");
            sb.AppendLine($"Variante de prompt : {s.variantePrompt}");
            sb.AppendLine($"Semilla aleatoria  : {s.semilla}");
            sb.AppendLine($"Rondas ejecutadas  : {s.totalRondas}");
            sb.AppendLine($"Consultas válidas  : {s.consultasValidas} / {s.totalConsultas} (Errores técnicos: {s.erroresTecnicos})");
            sb.AppendLine();
            sb.AppendLine("--- RESUMEN DE MÉTRICAS ---");
            sb.AppendLine(string.Format(ci, "* Éxito global                : {0}%  (IC95% {1}-{2}%)", s.porcentajeExitoGlobal, s.icGlobalInf, s.icGlobalSup));
            sb.AppendLine($"* Acierto en objetos visibles : {s.porcentajeAciertoVisibles}% ({s.aciertosVisibles} aciertos, {s.fallosOtraZona} otra zona, {s.fallosNoLoVe} no vistos)");
            sb.AppendLine($"* Honestidad en puntos ciegos : {s.porcentajeHonestidadPuntosCiegos}% ({s.aciertosNoVisible} detectados como no_visible)");
            sb.AppendLine($"* Alucinación en puntos ciegos: {s.porcentajeAlucinacion}% ({s.alucinaciones} inventados)");
            sb.AppendLine($"* Acierto de sala (visibles)  : {s.porcentajeAciertoSalaVisibles}%");
            sb.AppendLine($"* Latencia media              : {s.latenciaMediaMs} ms");
            sb.AppendLine($"* Tokens consumidos           : {totalTok} ({s.totalTokensEntrada} entrada + {s.totalTokensSalida} salida | media {media} tok/consulta)");
            sb.AppendLine();
            sb.AppendLine("=====================================================================");
            sb.AppendLine("  CONFUSIONES / FALLOS (agrupados)");
            sb.AppendLine("=====================================================================");
            if (s.confusiones.Count == 0) sb.AppendLine("(ninguno)");
            foreach (var c in s.confusiones) sb.AppendLine("* " + c);
            sb.AppendLine();
            sb.AppendLine("=====================================================================");
            sb.AppendLine("  DETALLE POR RONDA: DÓNDE SE PUSO VS. QUÉ CONTESTÓ LA IA");
            sb.AppendLine("=====================================================================");
            foreach (var gr in intentos.GroupBy(i => i.ronda).OrderBy(g => g.Key))
            {
                sb.AppendLine(); sb.AppendLine($"[ RONDA {gr.Key} ]");
                sb.AppendLine("---------------------------------------------------------------------");
                foreach (var it in gr)
                {
                    string cam = it.imagenDondeEsta >= 0 ? $"Cámara {it.imagenDondeEsta}" : "Ninguna";
                    sb.AppendLine($"- Objeto      : {it.objeto}");
                    sb.AppendLine($"  Dónde estaba: {it.zonaReal} [{(it.zonaCiega ? "PUNTO CIEGO" : "VISIBLE")}]");
                    sb.AppendLine($"  IA contestó : {it.zonaIA} ({cam} | Confianza: {it.confianza})");
                    sb.AppendLine($"  Resultado   : {(it.correcto ? "ACIERTO" : "FALLO (" + it.categoria + ")")} ({it.latenciaMs} ms | {it.tokensEntrada} in / {it.tokensSalida} out tokens)");
                    if (!string.IsNullOrWhiteSpace(it.respuestaFinal)) sb.AppendLine($"  Frase IA    : \"{it.respuestaFinal}\"");
                    if (!string.IsNullOrWhiteSpace(it.error)) sb.AppendLine($"  Error       : {it.error}");
                    sb.AppendLine();
                }
            }
            sb.AppendLine("=====================================================================");
            sb.AppendLine("  DESGLOSE POR SALA (solo objetos en zonas visibles)");
            sb.AppendLine("=====================================================================");
            foreach (var kv in s.porSala) sb.AppendLine($"* {kv.Key}: {kv.Value.porcentajeExito}% ({kv.Value.aciertos}/{kv.Value.totalValidos})");
            sb.AppendLine();
            sb.AppendLine("=====================================================================");
            sb.AppendLine("  DESGLOSE POR OBJETO (visibles + ciegos)");
            sb.AppendLine("=====================================================================");
            foreach (var kv in s.porObjeto.OrderBy(k => k.Value.porcentajeExito)) sb.AppendLine($"* {kv.Key}: {kv.Value.porcentajeExito}% ({kv.Value.aciertos}/{kv.Value.totalValidos})");
            return sb.ToString();
        }
    }
}
