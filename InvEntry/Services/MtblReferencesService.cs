using InvEntry.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace InvEntry.Services
{

    public interface IMtblReferencesService
    {
        Task<IEnumerable<MtblReference>> GetReferenceList(string refName);

        Task<IEnumerable<MtblReference>> GetAllReferences();

        Task<MtblReference> GetReference(string refName, string refCode);

        Task<MtblReference> GetReferenceByCode(string refName, string refCode);

        Task<List<string>> GetReferenceByValueList(string refName, string refValue);

       //s Task<MtblReference> GetReferenceByValue(string refName, string refValue);

        Task<MtblReference> CreatReference(MtblReference mtblReference);

        Task UpdateReference(MtblReference mtblReference);
    }

    public class MtblReferencesService : IMtblReferencesService
    {

        private readonly IMijmsApiService _mijmsApiService;

        public MtblReferencesService(IMijmsApiService mijmsApiService)
        {
            _mijmsApiService = mijmsApiService;
        }

        public async Task<MtblReference> CreatReference(MtblReference mtblReference)
        {
            return await _mijmsApiService.Post($"api/MtblReference/", mtblReference);
        }

        public async Task<IEnumerable<MtblReference>> GetAllReferences()
        {
            return await _mijmsApiService.GetEnumerable<MtblReference>("api/MtblReference");
        }

        public async Task<IEnumerable<MtblReference>> GetReferenceList(string refName)
        {
            return await _mijmsApiService.GetEnumerable<MtblReference>($"api/MtblReference/{refName}");
        }

/*        public async Task<IEnumerable<MtblReference>> GetProductCategoryList()
        {
            return await _mijmsApiService.GetEnumerable<ProductCategory>("api/productcategory/");

        }*/

        public async Task<MtblReference> GetReference(string refName, string refCode)
        {
            return await _mijmsApiService.Get<MtblReference>($"api/MtblReference/{refName}/{refCode}");
        }

        public async Task UpdateReference(MtblReference mtblReference)
        {
            await _mijmsApiService.Put($"api/MtblReference/", mtblReference);
        }

        public async Task<MtblReference> GetReferenceByCode(string refName, string refCode)
        {
            return await _mijmsApiService.Get<MtblReference>($"api/MtblReference/{refName}/{refCode}");
        }

        public async Task<List<string>> GetReferenceByValueList(string refName, string refValue)
        {
            var list = await GetReferenceList(refName);

            return list?.Select(x => x.RefValue).ToList()
                   ?? new List<string>();
        }

    }
}
