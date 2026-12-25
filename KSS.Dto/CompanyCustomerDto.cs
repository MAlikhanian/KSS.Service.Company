namespace KSS.Dto
{
    /// <summary>Request for the exact national-code company lookup.</summary>
    public class CompanyNationalIdLookupRequestDto
    {
        public string? NationalId { get; set; }
    }

    /// <summary>Result of the exact national-code lookup: Found is false and Company null on a miss.</summary>
    public class CompanyLookupResultDto
    {
        public bool Found { get; set; }
        public CompanyCustomerDto? Company { get; set; }
    }

    /// <summary>
    /// A company as the case-filing form shows it: the fields of the company create form, plus its id and
    /// active flag. Dates are calendar dates, "yyyy-MM-dd".
    /// </summary>
    public class CompanyCustomerDto
    {
        public Guid Id { get; set; }
        public string NationalId { get; set; } = string.Empty;
        public byte LegalFormId { get; set; }
        public string RegistrationDate { get; set; } = string.Empty;
        public string RegistrationNo { get; set; } = string.Empty;
        public string EconomicCode { get; set; } = string.Empty;
        public short RegistrationCountryId { get; set; }
        public short RegistrationRegionId { get; set; }
        public int RegistrationCityId { get; set; }
        public bool IsActive { get; set; }
        public List<CompanyCustomerNameDto> Names { get; set; } = new();
    }

    public class CompanyCustomerNameDto
    {
        public short LanguageId { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>
    /// Request to create a company with no access grant and no ownership link. Every field is nullable so
    /// that an absent value is detected and refused, never replaced by a default.
    /// </summary>
    public class CompanyUnlinkedAddDto
    {
        public string? NationalId { get; set; }
        public int? LegalFormId { get; set; }
        public string? RegistrationDate { get; set; }
        public string? RegistrationNo { get; set; }
        public string? EconomicCode { get; set; }
        public int? RegistrationCountryId { get; set; }
        public int? RegistrationRegionId { get; set; }
        public long? RegistrationCityId { get; set; }
        public List<CompanyCustomerNameInputDto>? Names { get; set; }
    }

    public class CompanyCustomerNameInputDto
    {
        public int? LanguageId { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>Request for company names by exact id.</summary>
    public class CompanyIdsRequestDto
    {
        public List<Guid>? Ids { get; set; }
    }

    /// <summary>The live companies among the requested ids; unknown and deleted ids are absent.</summary>
    public class CompanyNamesResultDto
    {
        public List<CompanyNamesDto> Companies { get; set; } = new();
    }

    /// <summary>A company's id, national id and live names. A company may have one name or several.</summary>
    public class CompanyNamesDto
    {
        public Guid Id { get; set; }
        public string NationalId { get; set; } = string.Empty;
        public List<CompanyCustomerNameDto> Names { get; set; } = new();
    }

    public class CompanyUnlinkedAddResultDto
    {
        public Guid Id { get; set; }
        public bool Created { get; set; }
    }
}
