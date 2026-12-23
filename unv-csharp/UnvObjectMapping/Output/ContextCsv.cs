using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace UnvObjectMapping.Output
{
    /// <summary>
    /// Context dökümünün CSV biçimi. Java tarafındaki bo-tools universecontext.ContextRows ile AYNI kolonlar
    /// ve aynı tablo çıkarma kuralı: UNV ile dönüştürülmüş UNX karşılaştırılabilsin.
    /// Excel'de doğrudan açılsın diye UTF-8 BOM + ';' ayraç.
    /// </summary>
    public static class ContextCsv
    {
        /// <summary>Varsayılan çıktı: her context tek satır.</summary>
        public const string Header =
            "TUR;UNIVERSE_YOL;UNIVERSE_CUID;CONTEXT;CONTEXT_ACIKLAMA;NOT";

        /// <summary>--joins çıktısı: her context'teki her join bir satır.</summary>
        public const string HeaderJoins =
            "TUR;UNIVERSE_YOL;UNIVERSE_CUID;CONTEXT;CONTEXT_ACIKLAMA;JOIN_DURUMU;JOIN_IFADESI;KARDINALITE;TABLOLAR;NOT";

        // TABLO.KOLON, SEMA.TABLO.KOLON ... (tırnaklar önceden temizlenir)
        private static readonly Regex Dotted =
            new Regex(@"[A-Za-z_][A-Za-z0-9_$#]*(?:\s*\.\s*[A-Za-z_][A-Za-z0-9_$#]*)+");
        private static readonly Regex StringLiteral = new Regex(@"'(?:[^']|'')*'");
        private static readonly Regex Spaces = new Regex(@"\s+");

        /// <summary>"A.X = B.Y" -> [A, B]; "SEMA.TABLO.KOLON" -> "SEMA.TABLO"; 'metin' sabitleri yok sayılır.</summary>
        public static List<string> TablesOf(string expression)
        {
            var result = new List<string>();
            if (expression == null) return result;
            string e = StringLiteral.Replace(expression, " ").Replace("\"", "").Replace("[", "").Replace("]", "");
            foreach (Match m in Dotted.Matches(e))
            {
                string[] parts = Spaces.Replace(m.Value, "").Split('.');
                if (parts.Length < 2) continue;
                string table = string.Join(".", parts, 0, parts.Length - 1);
                if (!result.Contains(table)) result.Add(table);
            }
            return result;
        }

        /// <summary>Varsayılan çıktıda tek satır (Header kolonları).</summary>
        public static string ContextLine(string type, string universePath, string universeCuid,
                                         string context, string description, string note)
        {
            return Cell(type) + ";" + Cell(universePath) + ";" + Cell(universeCuid) + ";" + Cell(context) + ";"
                 + Cell(Clean(description)) + ";" + Cell(Clean(note));
        }

        /// <summary>--joins çıktısında tek satır (HeaderJoins kolonları).</summary>
        public static string Line(string type, string universePath, string universeCuid, ContextJoin r)
        {
            string expr = Clean(r.Expression);
            return Cell(type) + ";" + Cell(universePath) + ";" + Cell(universeCuid) + ";" + Cell(r.Context) + ";"
                 + Cell(Clean(r.Description)) + ";" + Cell(r.State) + ";" + Cell(expr) + ";" + Cell(r.Cardinality) + ";"
                 + Cell(expr == null ? null : string.Join(", ", TablesOf(expr))) + ";" + Cell(Clean(r.Note));
        }

        public static void Write(string file, string header, IEnumerable<string> lines)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            using (var w = new StreamWriter(file, false, new UTF8Encoding(true)))
            {
                w.Write(header + "\r\n");
                foreach (string l in lines) w.Write(l + "\r\n");
            }
        }

        private static string Clean(string s)
        {
            if (s == null) return null;
            string t = s.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
            return t.Length == 0 ? null : t;
        }

        private static string Cell(string s)
        {
            if (s == null) return "";
            if (s.IndexOf(';') < 0 && s.IndexOf('"') < 0) return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }
}
