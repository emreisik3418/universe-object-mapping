using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UnvObjectMapping.Config;
using UnvObjectMapping.Credentials;
using UnvObjectMapping.Model;
using UnvObjectMapping.Output;
using UnvObjectMapping.Sdk;

namespace UnvObjectMapping.App
{
    /// <summary>
    /// "contexts" modu: UNV universe'lerin context'lerini ve her context'teki join'leri CSV'ye döker.
    /// SADECE OKUR (universe Designer'da açılır, kaydedilmez). DB'ye yazmaz.
    ///
    /// - Ortam: credentials.json'da tek ortam varsa o; birden fazlaysa --env HOST:6400 zorunlu.
    /// - --folder AKBANK\ALT : sadece bu klasör ve altı ("Universes" kökü hariç, / veya \ olur). Önce kökten aranır;
    ///                        bulunamazsa klasör adı / yol parçası ağacın herhangi bir yerinde (UNX_ODS -> AKBANK\UNX_ODS)
    /// - --universe metin    : sadece adında bu metin geçenler
    /// - --joins             : her context'teki join'leri de yaz (yoksa her context tek satır: ContextCsv.Header)
    /// - Designer donarsa (UniverseTimeout) sonlandırılır; her hatadan sonra ve her RestartEvery universe'te yeniden başlatılır.
    /// - Çıktı: reports\universe_context_unv_*.csv  (bo-tools UniverseContextApp ile aynı kolonlar)
    /// - Çıkış kodu: 0 = başarılı, 1 = bazı universe'ler okunamadı, 2 = hata.
    /// </summary>
    internal static class ContextRun
    {
        public const string Usage =
            "UnvObjectMapping contexts <credentials.json> [--env HOST:6400] [--folder AKBANK\\ALT] [--universe metin] [--joins]";

        public static int Execute(string[] args)
        {
            RunLog log = null;
            try
            {
                log = RunLog.Open(Path.Combine(Environment.CurrentDirectory, "logs"), "context_unv");   // "unv_*" DEĞİL: retry en yeni unv_*.log dosyasını okuyor
                return Run(args, log);
            }
            catch (Exception ex)
            {
                if (log != null) log.Error("Beklenmeyen hata, uygulama durduruldu", ex);
                else Console.WriteLine("[HATA] " + ex);
                return 2;
            }
            finally
            {
                log?.Dispose();
            }
        }

        private static int Run(string[] args, RunLog log)
        {
            // args[0] = "contexts"
            var positional = new List<string>();
            string envArg = null, folderArg = null, nameFilter = null;
            bool joins = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (Is(args[i], "--env") && i + 1 < args.Length) envArg = args[++i];
                else if (Is(args[i], "--folder") && i + 1 < args.Length) folderArg = args[++i];
                else if (Is(args[i], "--universe") && i + 1 < args.Length) nameFilter = args[++i].Trim();
                else if (Is(args[i], "--joins")) joins = true;
                else positional.Add(args[i]);
            }
            if (positional.Count != 1)
            {
                log.Error("Kullanım: " + Usage);
                log.Error("1 parametre (credentials.json) bekleniyordu, " + positional.Count + " geldi. Gelenler:");
                for (int i = 0; i < positional.Count; i++) log.Error("  [" + (i + 1) + "] " + positional[i]);
                return 2;
            }
            string folder = NormalizeFolder(folderArg);

            log.Info("Başladı (sadece okuma, universe'ler kaydedilmez). Log: " + log.Path);
            log.Info("Kapsam: " + (folder == null ? "tüm Universes ağacı" : folder + " ve altı")
                     + (string.IsNullOrEmpty(nameFilter) ? "" : ", adında '" + nameFilter + "' geçenler")
                     + (joins ? ", join'ler dahil" : ", context başına tek satır"));

            AppConfig config = AppConfig.Load(positional[0]);
            BoEnvironment env = PickEnvironment(config, envArg);
            if (env == null)
            {
                log.Error("Ortam seçilemedi. credentials.json'daki ortamlar: " +
                          string.Join(", ", config.Environments.Select(e => e.Cms)) + ". --env ile belirtin.");
                return 2;
            }
            string cms = env.Cms;
            var sbox = new SboxCredentialProvider(config.SboxEndpoint, config.SboxUsername, config.SboxPassword);
            Credential credential = sbox.Get(env.Sbox);

            List<UniverseInfo> all = UniverseBatchReader.WithRetry(cms + " CMS logon", log, () =>
            {
                using (var session = BoSession.Logon(cms, credential, UniverseBatchReader.AuthType))
                {
                    return UnvCatalog.ListUnv(session.InfoStore);
                }   // <- Logoff; Designer kendi oturumunu açar
            });
            List<UniverseInfo> universes = all.Where(u => InScope(u, folder, nameFilter, false)).ToList();
            if (universes.Count == 0 && folder != null)
            {
                universes = all.Where(u => InScope(u, folder, nameFilter, true)).ToList();
                if (universes.Count > 0)
                    log.Info("Klasör kökten bulunamadı, ağacın her yerinde arandı. Eşleşen klasörler: " +
                             string.Join(", ", universes.Select(u => u.FolderPath).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)));
            }
            log.Info("[" + cms + "] UNV: " + all.Count + ", kapsamdaki: " + universes.Count);
            if (universes.Count == 0)
            {
                log.Error("Kapsamda UNV yok. --folder / --universe değerini kontrol edin.");
                return 2;
            }

            var lines = new List<string>();
            int ok = 0, failed = 0, contexts = 0;
            DesignerHost designer = null;
            int sinceStart = 0;
            try
            {
                for (int i = 0; i < universes.Count; i++)
                {
                    UniverseInfo u = universes[i];
                    string path = PathOf(u);
                    string label = string.Format("[{0}] {1}/{2} {3}", cms, i + 1, universes.Count, path);

                    if (designer == null || sinceStart >= UniverseBatchReader.RestartEvery)
                    {
                        UniverseBatchReader.SafeDispose(designer, log);
                        designer = null;
                        try
                        {
                            designer = UniverseBatchReader.WithRetry(cms + " Designer başlatma/logon", log,
                                () => UniverseBatchReader.StartDesigner(credential, cms, log));
                        }
                        catch (Exception ex)
                        {
                            log.Error(label + " Designer açılamadı, kalan " + (universes.Count - i) + " UNV atlandı", ex);
                            for (int k = i; k < universes.Count; k++)
                            {
                                failed++;
                                lines.Add(NoteLine(PathOf(universes[k]), universes[k].Cuid, "OKUNAMADI: Designer açılamadı", joins));
                            }
                            break;
                        }
                        sinceStart = 0;
                    }
                    sinceStart++;

                    bool timedOut = false;
                    DesignerHost current = designer;
                    using (new Timer(_ => { timedOut = true; current.Kill(); },
                                     null, UniverseBatchReader.UniverseTimeout, Timeout.InfiniteTimeSpan))
                    {
                        try
                        {
                            List<ContextJoin> rows = designer.ReadContexts(u);
                            if (joins)
                                foreach (ContextJoin r in rows) lines.Add(ContextCsv.Line("UNV", path, u.Cuid, r));
                            else
                                lines.AddRange(ContextOnlyLines(path, u.Cuid, rows));
                            int c = rows.Where(r => r.Context != null).Select(r => r.Context).Distinct().Count();
                            contexts += c;
                            ok++;
                            log.Info(label + " OK (" + c + " context, " + rows.Count + " satır)");
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            lines.Add(NoteLine(path, u.Cuid, "OKUNAMADI: " + RunLog.Describe(ex), joins));
                            log.Error(label + " HATA" + (timedOut ? " (zaman aşımı, Designer sonlandırıldı)" : ""), ex);

                            // Hatadan sonra Designer'ın durumuna güvenme: kapat, sıradaki universe'te yeniden başlat
                            UniverseBatchReader.SafeDispose(designer, log);
                            designer = null;
                        }
                    }
                }
            }
            finally
            {
                UniverseBatchReader.SafeDispose(designer, log);
            }

            string file = Path.Combine(Environment.CurrentDirectory, "reports",
                "universe_context_unv_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            ContextCsv.Write(file, joins ? ContextCsv.HeaderJoins : ContextCsv.Header, lines);
            log.Info("Bitti. Universe: " + ok + " okundu, " + failed + " okunamadı; context: " + contexts +
                     "; satır: " + lines.Count);
            log.Info("Rapor: " + file);
            if (ok == 0) return 2;
            return failed == 0 ? 0 : 1;
        }

        /// <summary>Join satırlarını context başına tek satıra indirir (sıra korunur); context'siz notlar aynen kalır.</summary>
        internal static List<string> ContextOnlyLines(string path, string cuid, List<ContextJoin> rows)
        {
            var result = new List<string>();
            var seen = new HashSet<string>();
            foreach (ContextJoin r in rows)
            {
                if (r.Context == null)
                {
                    result.Add(ContextCsv.ContextLine("UNV", path, cuid, null, null, r.Note));
                    continue;
                }
                if (seen.Add(r.Context)) result.Add(ContextCsv.ContextLine("UNV", path, cuid, r.Context, r.Description, null));
            }
            return result;
        }

        private static string NoteLine(string path, string cuid, string note, bool joins)
        {
            return joins ? ContextCsv.Line("UNV", path, cuid, new ContextJoin { Note = note })
                         : ContextCsv.ContextLine("UNV", path, cuid, null, null, note);
        }

        /// <summary>"/Universes/AKBANK/ALT/Ad.unv" (Java dökümündeki UNX yollarıyla aynı biçim).</summary>
        internal static string PathOf(UniverseInfo u)
        {
            string folder = string.IsNullOrEmpty(u.FolderPath) ? "" : "/" + u.FolderPath.Replace('\\', '/');
            string name = u.Name.EndsWith(".unv", StringComparison.OrdinalIgnoreCase) ? u.Name : u.Name + ".unv";
            return "/Universes" + folder + "/" + name;
        }

        /// <summary>"/Universes/AKBANK\ALT/" -> "AKBANK\ALT" (Universes kökü hariç); boşsa null.</summary>
        internal static string NormalizeFolder(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Replace('/', '\\').Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (parts.Count > 0 && string.Equals(parts[0], "Universes", StringComparison.OrdinalIgnoreCase))
                parts.RemoveAt(0);
            return parts.Count == 0 ? null : string.Join("\\", parts);
        }

        /// <summary>
        /// anywhere=false: klasör kökten (AKBANK\ALT ve altı); true: klasör parçaları universe'ün klasör yolunun
        /// herhangi bir yerinde ardışık geçer (alt klasörler dahil). Büyük/küçük harf duyarsız.
        /// </summary>
        internal static bool InScope(UniverseInfo u, string folder, string nameFilter, bool anywhere)
        {
            if (folder != null)
            {
                string[] segs = folder.Split('\\');
                string[] parts = (u.FolderPath ?? "").Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)
                                                   .Select(p => p.Trim()).ToArray();
                int last = anywhere ? parts.Length - segs.Length : 0;
                bool found = false;
                for (int start = 0; !found && start <= last; start++)
                {
                    bool ok = start + segs.Length <= parts.Length;
                    for (int k = 0; ok && k < segs.Length; k++)
                        ok = string.Equals(parts[start + k], segs[k], StringComparison.OrdinalIgnoreCase);
                    found = ok;
                }
                if (!found) return false;
            }
            if (!string.IsNullOrEmpty(nameFilter) &&
                u.Name.IndexOf(nameFilter, StringComparison.CurrentCultureIgnoreCase) < 0)
                return false;
            return true;
        }

        private static BoEnvironment PickEnvironment(AppConfig config, string envArg)
        {
            if (envArg == null)
                return config.Environments.Count == 1 ? config.Environments[0] : null;
            return config.Environments.FirstOrDefault(e => string.Equals(e.Cms, envArg.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
