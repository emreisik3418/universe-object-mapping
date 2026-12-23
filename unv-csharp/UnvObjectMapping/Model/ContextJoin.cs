namespace UnvObjectMapping.Model
{
    /// <summary>
    /// Context dökümünde bir satır: bir context'teki bir join (ya da Note ile açıklama satırı).
    /// Java (UNX) dökümüyle aynı kolonlar: bkz. Output.ContextCsv.Header.
    /// </summary>
    public sealed class ContextJoin
    {
        public string Context { get; set; }
        public string Description { get; set; }
        /// <summary>UNV'de context'e eklenmiş join'ler: "INCLUDED" (Designer'da excluded/neutral kavramı yok).</summary>
        public string State { get; set; }
        public string Expression { get; set; }
        public string Cardinality { get; set; }
        public string Note { get; set; }
    }
}
