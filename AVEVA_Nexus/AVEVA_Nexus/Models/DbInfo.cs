namespace AVEVA_Nexus.Models
{
    public sealed class DbInfo
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public string Access { get; set; }
        public bool IsReadOnly { get; set; }
        public bool HasChanged { get; set; }
    }
}
