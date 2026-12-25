using KSS.Dto;
using KSS.Helper.CustomAttribute;
using KSS.Service.IService;
using Microsoft.AspNetCore.Mvc;

namespace KSS.Api.Controller
{
    /// <summary>
    /// Company names by exact id, for showing a case's company customer, called with the viewer's own token.
    ///
    /// A separate controller from CompanyLookupController so that its permission is its own: a class-level
    /// permission on that controller would also apply here. Gated at class level and on the action, because
    /// this is a plain controller and the section permission filter is not on its pipeline. The permission is
    /// read from the token's claims, issued at sign-in: a permission removed from the caller's roles keeps
    /// working until the token is re-issued.
    ///
    /// Not scoped to the caller's company grants or to the X-Company-Id header, by design: see
    /// CompanyLookupService. No [ApiController]: every refusal answers { "message": CODE }.
    /// </summary>
    [Route("Api/CompanyLookup")]
    [HasPermission(NamesPermission)]
    public class CompanyNamesController : ControllerBase
    {
        // Gated on Case.Read, not Case.Modify: a case's company customer, name and national ID, appears on the
        // Read-guarded case list and view, so every user who can view a case must be able to resolve it. A
        // Modify gate would hide it from read-only viewers of screens they are entitled to see. This wider
        // audience for national IDs is intentional; do not narrow it to Modify.
        public const string NamesPermission = "CustomerRisk.Case.Read";

        private readonly ICompanyLookupService _service;

        public CompanyNamesController(ICompanyLookupService service)
        {
            _service = service;
        }

        /// <summary>
        /// POST Api/CompanyLookup/NamesByIds: { ids } to the id, national id and live names of each live company
        /// among them. Exact ids only, at most 100 per call; unknown and deleted ids are absent.
        /// </summary>
        [HttpPost("NamesByIds")]
        [HasPermission(NamesPermission)]
        public async Task<IActionResult> NamesByIds([FromBody] CompanyIdsRequestDto? request)
        {
            if (!ModelState.IsValid || request == null)
                return StatusCode(400, new { message = CompanyCustomerCodes.InvalidIds });
            try
            {
                return Ok(await _service.NamesByIdsAsync(request.Ids));
            }
            catch (CompanyCustomerRefusedException refused)
            {
                return StatusCode(refused.Status, new { message = refused.Code });
            }
        }
    }
}
