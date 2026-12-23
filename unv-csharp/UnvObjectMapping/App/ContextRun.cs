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
    /// - --folder AKBANK\ALT : sadece bu klasör ve altı ("Universes" kökü hariç, / veya \ olur)
    /// - --universe metin    : sadece adında bu metin geçenler
    /// - Designer donarsa (UniverseTimeout) sonlandırılır; her hatadan sonra ve her RestartEvery universe'te yeniden başlatılır.
    /// - Çıktı: reports\universe_context_unv_*.csv  (bo-tools UniverseContextApp ile aynı kolonlar)
    /// - Çıkış kodu: 0 = başarılı, 1 = bazı universe'ler okunamadı, 2 = hata.
    /// </summary>
    internal static class ContextRun
    {
        public const string Usage =
            "UnvObjectMapping contexts <credentials.json> [--env HOST:6400] [--folder AKBANK\\ALT] [--universe metin]";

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
            for (int i = 1; i < args.Length; i++)
            {
                if (Is(args[i], "--env") && i + 1 < args.Length) envArg = args[++i];
                else if (Is(args[i], "--folder") && i + 1 < args.Length) folderArg = args[++i];
                else if (Is(args[i], "--universe") && i + 1 < args.Length) nameFilter = args[++i].Trim();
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
                     + (string.IsNullOrEmpty(nameFilter) ? "" : ", adında '" + nameFilter + "' geçenler"));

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
            List<UniverseInfo> universes = all.Where(u => InScope(u, folder, nameFilter)).ToList();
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
                                lines.Add(ContextCsv.Line("UNV", PathOf(universes[k]), universes[k].Cuid,
                                    new ContextJoin { Note = "OKUNAMADI: Designer açılamadı" }));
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
                            foreach (ContextJoin r in rows) lines.Add(ContextCsv.Line("UNV", path, u.Cuid, r));
                            int c = rows.Where(r => r.Context != null).Select(r => r.Context).Distinct().Count();
                            contexts += c;
                            ok++;
                            log.Info(label + " OK (" + c + " context, " + rows.Count + " satır)");
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            lines.Add(ContextCsv.Line("UNV", path, u.Cuid,
                                new ContextJoin { Note = "OKUNAMADI: " + RunLog.Describe(ex) }));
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
            ContextCsv.Write(file, lines);
            log.Info("Bitti. Universe: " + ok + " okundu, " + failed + " okunamadı; context: " + contexts +
                     "; satır: " + lines.Count);
            log.Info("Rapor: " + file);
            if (ok == 0) return 2;
            return failed == 0 ? 0 : 1;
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

        internal static bool InScope(UniverseInfo u, string folder, string nameFilter)
        {
            if (folder != null)
            {
                string f = u.FolderPath ?? "";
                if (!string.Equals(f, folder, StringComparison.OrdinalIgnoreCase) &&
                    !f.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))
                    return false;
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
