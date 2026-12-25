using KSS.Dto;

namespace KSS.Service.IService
{
    /// <summary>
    /// Company lookup and creation for case filing. Neither method is scoped to the caller's company
    /// grants; see CompanyLookupService for why.
    /// </summary>
    public interface ICompanyLookupService
    {
        /// <summary>Exact match on one national code among live companies, in any country. Never a list.</summary>
        Task<CompanyLookupResultDto> FindByNationalIdAsync(string? nationalId);

        /// <summary>
        /// Creates the company, its name translations and its initial name-history entry. Writes no access
        /// grant and no ownership link. Refuses, never defaults, a missing or invalid field.
        /// </summary>
        Task<CompanyUnlinkedAddResultDto> AddUnlinkedAsync(CompanyUnlinkedAddDto dto);

        /// <summary>
        /// The id, national id and live names of each live company among the given ids. Exact ids only, at
        /// most 100 per call; unknown, deleted and empty ids are absent, and repeated ids appear once.
        /// </summary>
        Task<CompanyNamesResultDto> NamesByIdsAsync(IReadOnlyCollection<Guid>? ids);
    }

    /// <summary>A refused lookup or create: the HTTP status and the stable code returned as the message.</summary>
    public class CompanyCustomerRefusedException : Exception
    {
        public int Status { get; }
        public string Code { get; }

        public CompanyCustomerRefusedException(int status, string code) : base(code)
        {
            Status = status;
            Code = code;
        }
    }

    /// <summary>The stable codes returned by the lookup and create.</summary>
    public static class CompanyCustomerCodes
    {
        public const string InvalidNationalId = "INVALID_NATIONAL_ID";
        public const string DuplicateNationalId = "DUPLICATE_NATIONAL_ID";
        public const string NationalIdHeldByDeletedCompany = "NATIONAL_ID_HELD_BY_DELETED_COMPANY";
        public const string DuplicateRegistrationNo = "DUPLICATE_REGISTRATION_NO";
        public const string DuplicateEconomicCode = "DUPLICATE_ECONOMIC_CODE";
        public const string FieldsRequired = "COMPANY_FIELDS_REQUIRED";
        public const string FieldsInvalid = "COMPANY_FIELDS_INVALID";
        public const string InvalidLegalForm = "INVALID_LEGAL_FORM";
        public const string TooManyIds = "TOO_MANY_IDS";
        public const string InvalidIds = "INVALID_IDS";
    }
}
