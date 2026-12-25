using KSS.Dto;
using KSS.Helper.CustomAttribute;
using KSS.Service.IService;
using Microsoft.AspNetCore.Mvc;

namespace KSS.Api.Controller
{
    /// <summary>
    /// Company lookup and creation for case filing, called with the filer's own token.
    ///
    /// Gated on the case-filing permission, at class level and on each action, because this is a plain
    /// controller: the section permission filter is not on its pipeline, so an action without an explicit
    /// permission would be open. The permission is read from the token's claims, which are issued at
    /// sign-in: a permission removed from the caller's roles keeps working until the token is re-issued.
    ///
    /// Not scoped to the caller's company grants or to the X-Company-Id header, by design; see
    /// CompanyLookupService. No [ApiController]: every refusal answers { "message": CODE }, including a
    /// body that does not bind.
    /// </summary>
    [Route("Api/CompanyLookup")]
    [HasPermission(CaseFilingPermission)]
    public class CompanyLookupController : ControllerBase
    {
        public const string CaseFilingPermission = "CustomerRisk.Case.Modify";

        private readonly ICompanyLookupService _service;

        public CompanyLookupController(ICompanyLookupService service)
        {
            _service = service;
        }

        /// <summary>
        /// POST Api/CompanyLookup/FindByNationalId: exact match on one national code, across all companies
        /// by design. A POST so the code never appears in a URL. A miss is 200 with found = false.
        /// </summary>
        [HttpPost("FindByNationalId")]
        [HasPermission(CaseFilingPermission)]
        public async Task<IActionResult> FindByNationalId([FromBody] CompanyNationalIdLookupRequestDto? request)
        {
            if (!ModelState.IsValid || request == null)
                return Refusal(400, CompanyCustomerCodes.InvalidNationalId);
            try
            {
                return Ok(await _service.FindByNationalIdAsync(request.NationalId));
            }
            catch (CompanyCustomerRefusedException refused)
            {
                return Refusal(refused.Status, refused.Code);
            }
        }

        /// <summary>
        /// POST Api/CompanyLookup/AddUnlinked: creates the company and its names, with no access grant and
        /// no ownership link.
        /// </summary>
        [HttpPost("AddUnlinked")]
        [HasPermission(CaseFilingPermission)]
        public async Task<IActionResult> AddUnlinked([FromBody] CompanyUnlinkedAddDto? request)
        {
            if (!ModelState.IsValid || request == null)
                return Refusal(400, CompanyCustomerCodes.FieldsInvalid);
            try
            {
                return Ok(await _service.AddUnlinkedAsync(request));
            }
            catch (CompanyCustomerRefusedException refused)
            {
                return Refusal(refused.Status, refused.Code);
            }
        }

        private ObjectResult Refusal(int status, string code) => StatusCode(status, new { message = code });
    }
}
