using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnvObjectMapping.Model;

namespace UnvObjectMapping.Sdk
{
    /// <summary>
    /// Universe Design Tool (designer.exe) oturumu.
    ///
    /// - Designer 64-bit ayrı süreçte çalışır; x86 uygulamamızdan geç bağlama (dynamic / IDispatch)
    ///   ile erişilir (tipli Interop E_NOINTERFACE verir).
    /// - Her universe okunduktan sonra Close() edilir ve COM referansları bırakılır.
    /// - Dispose: Quit + COM bırakma; süreç 10 sn içinde kapanmazsa SADECE bizim başlattığımız
    ///   designer.exe sonlandırılır. Böylece arka planda designer.exe birikmez.
    /// </summary>
    public sealed class DesignerHost : IDisposable
    {
        private dynamic app;
        private readonly int? pid;

        private DesignerHost(dynamic app, int? pid)
        {
            this.app = app;
            this.pid = pid;
        }

        public int? ProcessId => pid;

        public static DesignerHost Start()
        {
            var before = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName("designer")) before.Add(p.Id);

            Type t = Type.GetTypeFromProgID("Designer.Application", true);
            dynamic app = Activator.CreateInstance(t);

            int? pid = null;
            foreach (var p in Process.GetProcessesByName("designer"))
                if (!before.Contains(p.Id)) { pid = p.Id; break; }

            var host = new DesignerHost(app, pid);
            try
            {
                app.Visible = false;
                app.Interactive = false;   // diyalog açıp beklemesin
            }
            catch
            {
                host.Dispose();
                throw;
            }
            return host;
        }

        public void Logon(Credential credential, string cms, string authType)
        {
            app.Logon(credential.Username, credential.Password, cms, authType);
        }

        /// <summary>Universe'ü CMS'ten açar, class/object'leri ve tabloları okur, kapatır.</summary>
        public UniverseContent Read(UniverseInfo universe)
        {
            dynamic universes = null;
            dynamic unv = null;
            try
            {
                universes = app.Universes;
                unv = universes.OpenFromEnterprise(universe.FolderPath, universe.Name);

                var result = new List<UniverseObject>();
                dynamic classes = unv.Classes;
                if ((object)classes != null)
                {
                    foreach (dynamic cls in classes)
                    {
                        Collect(cls, null, result);
                        Release(cls);
                    }
                    Release(classes);
                }

                // Tablolar: hata olursa nesneler yine geçerli kalır
                var tables = new List<UniverseTable>();
                Exception tableError = null;
                try
                {
                    var unique = new HashSet<UniverseTable>();
                    dynamic unvTables = unv.Tables;
                    if ((object)unvTables != null)
                    {
                        foreach (dynamic t in unvTables)
                        {
                            UniverseTable ut = ToUniverseTable(t, 0);
                            if (ut != null && unique.Add(ut)) tables.Add(ut);

                            // Alias: asıl tablo satırına ek olarak alias'ın kendisi de yazılır
                            // TABLE_NAME = "Alias.<alias adı>", DERIVED_SCRIPT = işaret ettiği asıl tablo
                            dynamic table = t;
                            if (ut != null && TryBool(() => table.IsAlias))
                            {
                                var alias = new UniverseTable(UniverseTable.AliasPrefix + Convert.ToString(table.Name), ut.Name);
                                if (unique.Add(alias)) tables.Add(alias);
                            }
                            Release((object)t);
                        }
                        Release((object)unvTables);
                    }
                }
                catch (Exception ex)
                {
                    tableError = ex;
                }

                return new UniverseContent(result, tables, tableError);
            }
            finally
            {
                if ((object)unv != null)
                {
                    try { unv.Close(); } catch (Exception ex) { Console.WriteLine("[UYARI] Universe kapatılamadı: " + ex.Message); }
                    Release((object)unv);
                }
                Release((object)universes);
            }
        }

        /// <summary>
        /// Universe'ü CMS'ten açar, context'leri ve her context'teki join'leri okur, kapatır. SADECE OKUR, kaydetmez.
        /// Designer'da context = içine alınmış join listesi; bu join'ler "INCLUDED" yazılır.
        /// Context yoksa / boşsa açıklama satırı (Note) döner.
        /// </summary>
        public List<ContextJoin> ReadContexts(UniverseInfo universe)
        {
            dynamic universes = null;
            dynamic unv = null;
            try
            {
                universes = app.Universes;
                unv = universes.OpenFromEnterprise(universe.FolderPath, universe.Name);

                var rows = new List<ContextJoin>();
                dynamic contexts = unv.Contexts;
                int contextCount = (object)contexts == null ? 0 : TryInt(() => contexts.Count) ?? 0;
                if (contextCount == 0)
                {
                    dynamic u = unv;
                    int? joinCount = TryInt(() => u.Joins.Count);
                    rows.Add(new ContextJoin { Note = "context yok (" + (joinCount.HasValue ? joinCount.Value.ToString() : "?") + " join)" });
                    Release((object)contexts);
                    return rows;
                }

                foreach (dynamic ctx in contexts)
                {
                    dynamic c = ctx;
                    string name = TryString(() => c.Name);
                    string desc = TryString(() => c.Description);
                    int before = rows.Count;

                    dynamic joins = null;
                    try { joins = c.Joins; } catch { /* yoksay */ }
                    if ((object)joins != null)
                    {
                        foreach (dynamic j in joins)
                        {
                            dynamic jn = j;
                            rows.Add(new ContextJoin
                            {
                                Context = name,
                                Description = desc,
                                State = "INCLUDED",
                                Expression = TryString(() => jn.Expression),
                                Cardinality = TryString(() => jn.Cardinality)
                            });
                            Release((object)j);
                        }
                        Release((object)joins);
                    }
                    if (rows.Count == before)
                        rows.Add(new ContextJoin { Context = name, Description = desc, Note = "join yok" });
                    Release((object)ctx);
                }
                Release((object)contexts);
                return rows;
            }
            finally
            {
                if ((object)unv != null)
                {
                    try { unv.Close(); } catch (Exception ex) { Console.WriteLine("[UYARI] Universe kapatılamadı: " + ex.Message); }
                    Release((object)unv);
                }
                Release((object)universes);
            }
        }

        /// <summary>
        /// Java/UNX ile aynı kurallar: derived -> "Derived.&lt;ad&gt;" + SQL, alias -> asıl tablo, fiziksel -> adı.
        /// (Alias'ın kendi satırı "Alias.&lt;ad&gt;" çağıran yerde ayrıca eklenir.)
        /// </summary>
        private static UniverseTable ToUniverseTable(dynamic t, int depth)
        {
            string name = Convert.ToString(t.Name);

            if (TryBool(() => t.IsDerived))
            {
                string sql = TryString(() => t.SqlOfDerivedTable);
                return new UniverseTable("Derived." + name, Clean(sql));
            }

            if (depth < 20 && TryBool(() => t.IsAlias))
            {
                object original = null;
                try { original = t.OriginalTable; } catch { /* yoksay */ }
                if (original != null)
                {
                    try { return ToUniverseTable((dynamic)original, depth + 1); }
                    finally { Release(original); }
                }
            }

            return new UniverseTable(name, null);
        }

        private static bool TryBool(Func<object> get)
        {
            try { return Convert.ToBoolean(get()); } catch { return false; }
        }

        private static string TryString(Func<object> get)
        {
            try { return Convert.ToString(get()); } catch { return null; }
        }

        private static void Collect(dynamic cls, string parentPath, List<UniverseObject> result)
        {
            string name = Convert.ToString(cls.Name);
            string path = parentPath == null ? name : parentPath + "\\" + name;

            dynamic objects = cls.Objects;
            if ((object)objects != null)
            {
                foreach (dynamic o in objects)
                {
                    result.Add(new UniverseObject
                    {
                        Id = Convert.ToString(o.Id),
                        Name = Convert.ToString(o.Name),
                        Path = path,
                        Select = Clean(Convert.ToString(o.Select)),
                        Where = Clean(Convert.ToString(o.Where)),
                        State = Convert.ToBoolean(o.Show) ? "ACTIVE" : "HIDDEN",
                        Qualification = TryInt(() => o.Qualification)
                    });
                    Release(o);
                }
                Release(objects);
            }

            dynamic subClasses = cls.Classes;
            if ((object)subClasses != null)
            {
                foreach (dynamic sub in subClasses)
                {
                    Collect(sub, path, result);
                    Release(sub);
                }
                Release(subClasses);
            }
        }

        private static int? TryInt(Func<object> get)
        {
            try { return Convert.ToInt32(get()); } catch { return null; }
        }

        private static string Clean(string sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return null;
            return sql.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        }

        private static void Release(object o)
        {
            if (o != null && Marshal.IsComObject(o))
            {
                try { Marshal.FinalReleaseComObject(o); } catch { /* yoksay */ }
            }
        }

        /// <summary>Donma durumunda (watchdog) bizim designer.exe sürecimizi sonlandırır.</summary>
        public void Kill()
        {
            if (!pid.HasValue) return;
            try { Process.GetProcessById(pid.Value).Kill(); }
            catch { /* zaten kapanmış */ }
        }

        /// <summary>
        /// Designer'ı kapatır. ASLA exception fırlatmaz: Designer süreci ölmüş olsa bile
        /// (ör. watchdog sonlandırdıysa) güvenle çağrılabilir.
        /// Not: dynamic değişkende "app != null" bile COM nesnesine dokunur; bu yüzden (object) ile kontrol edilir.
        /// </summary>
        public void Dispose()
        {
            object comApp = app;
            app = null;
            if (comApp != null)
            {
                try { ((dynamic)comApp).Quit(); }
                catch (Exception ex) { Console.WriteLine("[UYARI] Designer Quit: " + ex.Message); }
                Release(comApp);
            }
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            catch { /* yoksay */ }

            if (pid.HasValue)
            {
                try
                {
                    var proc = Process.GetProcessById(pid.Value);
                    if (!proc.WaitForExit(10000))
                    {
                        proc.Kill();
                        Console.WriteLine("[UYARI] designer.exe (PID " + pid + ") kapanmadı, sonlandırıldı.");
                    }
                }
                catch (Exception) { /* zaten kapanmış */ }
            }
        }
    }
}
