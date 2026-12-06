using InvEntry.Models;
using System.Threading.Tasks;

namespace InvEntry.Services
{
    public interface IDatabaseBackupService
    {
        Task<DatabaseBackupResult> CreateBackupAsync();
    }

    public class DatabaseBackupService : IDatabaseBackupService
    {
        private readonly IMijmsApiService _mijmsApiService;

        public DatabaseBackupService(IMijmsApiService mijmsApiService)
        {
            _mijmsApiService = mijmsApiService;
        }

        public async Task<DatabaseBackupResult> CreateBackupAsync()
        {
            return await _mijmsApiService.PostResponse<DatabaseBackupResult>("api/DatabaseBackup");
        }
    }
}
