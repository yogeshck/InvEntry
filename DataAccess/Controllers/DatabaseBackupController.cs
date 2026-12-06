using DataAccess.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAccess.Controllers
{
    /// <summary>
    /// Creates a full database backup on the SQL Server.
    /// Folder and company short name come from MTBL_REFERENCES:
    ///   ref_name = 'BACKUP', ref_code = 'FOLDER'               -> ref_value = backup folder
    ///   ref_name = 'BACKUP', ref_code = 'COMPANY_SHORT_NAME'   -> ref_value = e.g. mtm
    /// File name: mijms_{shortname}_{yyyyMMddHHmm}.bak
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    public class DatabaseBackupController : ControllerBase
    {
        private const string RefName = "BACKUP";
        private const string FolderRefCode = "FOLDER";
        private const string CompanyRefCode = "COMPANY_SHORT_NAME";

        private readonly MijmsContext _context;

        public DatabaseBackupController(MijmsContext context)
        {
            _context = context;
        }

        // POST api/DatabaseBackup
        [HttpPost]
        public async Task<ActionResult<DatabaseBackupResult>> Post()
        {
            var folder = await GetReferenceValueAsync(FolderRefCode);
            if (string.IsNullOrWhiteSpace(folder))
                return BadRequest($"Backup folder is not set (MTBL_REFERENCES: {RefName} / {FolderRefCode}).");

            var companyShort = await GetReferenceValueAsync(CompanyRefCode);
            if (string.IsNullOrWhiteSpace(companyShort))
                return BadRequest($"Company short name is not set (MTBL_REFERENCES: {RefName} / {CompanyRefCode}).");

            folder = folder.Trim();
            if (!Path.IsPathFullyQualified(folder) || folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                return BadRequest("Backup folder must be a full, valid path.");

            // Keep only letters and digits so the file name stays safe.
            var shortName = new string(companyShort.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (shortName.Length == 0)
                return BadRequest("Company short name has no usable characters.");

            Directory.CreateDirectory(folder);

            var fileName = $"mijms_{shortName}_{DateTime.Now:yyyyMMddHHmm}.bak";
            var fullPath = Path.Combine(folder, fileName);

            // BACKUP cannot take parameters for the database name or file path, so both are escaped.
            var databaseName = _context.Database.GetDbConnection().Database;
            var sql = $"BACKUP DATABASE [{databaseName.Replace("]", "]]")}] " +
                      $"TO DISK = N'{fullPath.Replace("'", "''")}' " +
                      "WITH INIT, CHECKSUM, STATS = 10";

            _context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
            await _context.Database.ExecuteSqlRawAsync(sql);

            return Ok(new DatabaseBackupResult
            {
                FileName = fileName,
                FilePath = fullPath
            });
        }

        private async Task<string?> GetReferenceValueAsync(string refCode)
        {
            return await _context.MtblReferences
                .AsNoTracking()
                .Where(x => x.RefName == RefName && x.RefCode == refCode && x.IsActive)
                .Select(x => x.RefValue)
                .FirstOrDefaultAsync();
        }
    }

    public class DatabaseBackupResult
    {
        public string FileName { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
    }
}
