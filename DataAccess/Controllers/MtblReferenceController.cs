using DataAccess.Models;
using DataAccess.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataAccess.Controllers
{
        [Route("api/[controller]")]
        [ApiController]
        public class MtblReferenceController : ControllerBase
        {

            private readonly IRepositoryBase<MtblReference> _mtblReference;
            private readonly IUnitOfWork _unitOfWork;
            private readonly MijmsContext _context;

            public MtblReferenceController(IRepositoryBase<MtblReference> mtblReferenceRepo,
                                           IUnitOfWork unitOfWork,
                                           MijmsContext context)
            {
                _mtblReference = mtblReferenceRepo;
                _unitOfWork = unitOfWork;
                _context = context;
            }

            // GET: api/<MtblReferenceController>
            [HttpGet]
            public IEnumerable<MtblReference> Get()
            {
                return _mtblReference.GetAll();
            }

            // GET api/<MtblReferenceController>/5
            [HttpGet("{refName}")]
            public IEnumerable<MtblReference> Get(string refName)
            {
                return _mtblReference.GetList(x => (x.RefName == refName ))
                                         .OrderBy(x => x.SortSeq);
            }

            // GET api/<MtblReferenceController>/5
            public string RefCode { get; set; } = null!;
            [HttpGet("{refName}/{refCode}")]
            public MtblReference? Get(string refName, string refCode)
            {
                return _mtblReference.Get(x => (x.RefName == refName && x.RefCode == refCode));
            }

            // POST api/<MtblReferenceController>
            // System lists (is_system = 1) are maintained by developers through SQL only.
            // This check is the real protection; the WPF screen also hides those rows.
            [HttpPost]
            public async Task<ActionResult<MtblReference>> Post([FromBody] MtblReference value)
            {
                if (await IsSystemNameAsync(value.RefName))
                    return StatusCode(StatusCodes.Status403Forbidden, "This reference list is a system list and cannot be changed.");

                value.IsSystem = false; // users can never create system rows
                _mtblReference.Add(value);
                await _unitOfWork.SaveChangesAsync();
                return Ok(value);
            }

            // PUT api/<MtblReferenceController>
            [HttpPut]
            public async Task<IActionResult> Put([FromBody] MtblReference value)
            {
                var existing = await _context.MtblReferences
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Gkey == value.Gkey);

                if (existing is null)
                    return NotFound();

                if (existing.IsSystem || await IsSystemNameAsync(value.RefName))
                    return StatusCode(StatusCodes.Status403Forbidden, "This reference row is a system row and cannot be changed.");

                value.IsSystem = false; // the flag is set only through SQL
                _mtblReference.Update(value);
                await _unitOfWork.SaveChangesAsync();
                return NoContent();
            }

            private Task<bool> IsSystemNameAsync(string? refName) =>
                _context.MtblReferences.AnyAsync(x => x.RefName == refName && x.IsSystem);

            // DELETE api/<MtblReferenceController>/5
/*            [HttpDelete("{voucherNbr}")]
            public void Delete(string voucherNbr)
            {

                var finDayBook = _mtblReference.Get(x => x.VoucherNbr == voucherNbr);

                if (finDayBook is not null)
                    _mtblReference.Remove(finDayBook);


            }*/
        }
    

}
