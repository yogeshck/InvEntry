namespace InvEntry.Models
{
    /// <summary>Result of a database backup created on the server.</summary>
    public class DatabaseBackupResult
    {
        public string FileName { get; set; } = string.Empty;

        public string FilePath { get; set; } = string.Empty;
    }
}
