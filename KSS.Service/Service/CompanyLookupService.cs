using System.Globalization;
using KSS.Dto;
using KSS.Entity;
using KSS.Repository.IRepository;
using KSS.Service.IService;
using Microsoft.EntityFrameworkCore;

namespace KSS.Service.Service
{
    /// <summary>
    /// Company lookup and creation for case filing.
    ///
    /// Deliberately NOT scoped to the caller's company grants: a case filer must be able to find an
    /// existing company before filing, and the companies filed against are not ones the filer is
    /// granted on. The lookup returns at most one exact match on a national code, and only the fields of
    /// the company create form. The create writes the company and its names only: no access grant and no
    /// ownership link, so a company created here is visible through the ordinary Company reads only to
    /// holders of an estate-wide role grant.
    /// </summary>
    public class CompanyLookupService : ICompanyLookupService
    {
        private const short Persian = 12;
        private const short English = 10;
        private const int RegistrationNoMax = 30;
        private const int EconomicCodeMax = 20;
        private const int NameMax = 150;
        public const int NamesByIdsMax = 100;

        private readonly ICompanyRepository _companies;
        private readonly ITranslationRepository _translations;
        private readonly INameHistoryRepository _nameHistories;
        private readonly INameHistoryTranslationRepository _nameHistoryTranslations;
        private readonly ILegalFormRepository _legalForms;

        public CompanyLookupService(
            ICompanyRepository companies,
            ITranslationRepository translations,
            INameHistoryRepository nameHistories,
            INameHistoryTranslationRepository nameHistoryTranslations,
            ILegalFormRepository legalForms)
        {
            _companies = companies;
            _translations = translations;
            _nameHistories = nameHistories;
            _nameHistoryTranslations = nameHistoryTranslations;
            _legalForms = legalForms;
        }

        public async Task<CompanyLookupResultDto> FindByNationalIdAsync(string? nationalId)
        {
            if (!IsNationalId(nationalId))
                throw Refused(400, CompanyCustomerCodes.InvalidNationalId);

            var matches = (await _companies.ToListAsync(c => c.NationalId == nationalId && c.DeletedAt == null)).ToList();
            if (matches.Count == 0)
                return new CompanyLookupResultDto { Found = false, Company = null };
            // The same code can exist under two countries; the caller must not be handed a choice.
            if (matches.Count > 1)
                throw Refused(409, CompanyCustomerCodes.DuplicateNationalId);

            var company = matches[0];
            var names = await _translations.ToListAsync(t => t.CompanyId == company.Id && t.DeletedAt == null);
            return new CompanyLookupResultDto
            {
                Found = true,
                Company = new CompanyCustomerDto
                {
                    Id = company.Id,
                    NationalId = company.NationalId,
                    LegalFormId = company.LegalFormId,
                    RegistrationDate = company.RegistrationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    RegistrationNo = company.RegistrationNo,
                    EconomicCode = company.EconomicCode,
                    RegistrationCountryId = company.RegistrationCountryId,
                    RegistrationRegionId = company.RegistrationRegionId,
                    RegistrationCityId = company.RegistrationCityId,
                    IsActive = company.IsActive,
                    Names = names.OrderBy(t => t.LanguageId)
                        .Select(t => new CompanyCustomerNameDto { LanguageId = t.LanguageId, Name = t.Name })
                        .ToList(),
                },
            };
        }

        public async Task<CompanyUnlinkedAddResultDto> AddUnlinkedAsync(CompanyUnlinkedAddDto dto)
        {
            if (dto == null)
                throw Refused(400, CompanyCustomerCodes.FieldsInvalid);

            // 1. Required: absent, zero or blank is refused. Nothing is filled in.
            var registrationNo = dto.RegistrationNo?.Trim();
            var economicCode = dto.EconomicCode?.Trim();
            var names = dto.Names ?? new List<CompanyCustomerNameInputDto>();
            // At least one name, Persian or Latin; either alone is enough.
            var anyName = names.Any(n => n != null && !string.IsNullOrWhiteSpace(n.Name));
            if (string.IsNullOrWhiteSpace(dto.NationalId)
                || dto.LegalFormId is null or 0
                || string.IsNullOrWhiteSpace(dto.RegistrationDate)
                || string.IsNullOrEmpty(registrationNo)
                || string.IsNullOrEmpty(economicCode)
                || dto.RegistrationCountryId is null or 0
                || dto.RegistrationRegionId is null or 0
                || dto.RegistrationCityId is null or 0
                || !anyName)
                throw Refused(400, CompanyCustomerCodes.FieldsRequired);

            // 2. Form: dates, ranges, lengths and the names list.
            if (!DateTime.TryParseExact(dto.RegistrationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var registrationDate)
                || dto.RegistrationCountryId is < 0 or > short.MaxValue
                || dto.RegistrationRegionId is < 0 or > short.MaxValue
                || dto.RegistrationCityId is < 0 or > int.MaxValue
                || dto.LegalFormId < 0
                || registrationNo!.Length > RegistrationNoMax
                || economicCode!.Length > EconomicCodeMax
                || !IsPrintableAscii(registrationNo)
                || !IsPrintableAscii(economicCode)
                || !NamesAreValid(names))
                throw Refused(400, CompanyCustomerCodes.FieldsInvalid);

            // 3. The national code.
            if (!IsNationalId(dto.NationalId))
                throw Refused(400, CompanyCustomerCodes.InvalidNationalId);
            var nationalId = dto.NationalId!;

            // 4. The legal form must exist and be live.
            if (dto.LegalFormId > byte.MaxValue)
                throw Refused(400, CompanyCustomerCodes.InvalidLegalForm);
            var legalFormId = (byte)dto.LegalFormId!.Value;
            if (!(await _legalForms.ToListAsync(l => l.Id == legalFormId && l.DeletedAt == null && l.IsActive)).Any())
                throw Refused(400, CompanyCustomerCodes.InvalidLegalForm);

            var country = (short)dto.RegistrationCountryId!.Value;

            // 5. Duplicates. DUPLICATE_NATIONAL_ID is returned exactly when the lookup would find the code
            // (a live company, any country), so a caller that looks up again finds the company. The unique
            // indexes on the company table also hold deleted rows, so a code held only by a deleted company
            // in the same country gets its own code: looking up again would find nothing.
            if ((await _companies.ToListAsync(c => c.NationalId == nationalId && c.DeletedAt == null)).Any())
                throw Refused(409, CompanyCustomerCodes.DuplicateNationalId);
            if ((await _companies.ToListAsync(c => c.RegistrationCountryId == country && c.NationalId == nationalId)).Any())
                throw Refused(409, CompanyCustomerCodes.NationalIdHeldByDeletedCompany);
            if ((await _companies.ToListAsync(c => c.RegistrationCountryId == country && c.RegistrationNo == registrationNo)).Any())
                throw Refused(409, CompanyCustomerCodes.DuplicateRegistrationNo);
            if ((await _companies.ToListAsync(c => c.RegistrationCountryId == country && c.EconomicCode == economicCode)).Any())
                throw Refused(409, CompanyCustomerCodes.DuplicateEconomicCode);

            // 6. The rows, saved together. The initial name-history entry starts on the supplied
            // registration date, as the names' first period.
            var company = new Company
            {
                Id = Guid.CreateVersion7(),
                LegalFormId = legalFormId,
                RegistrationDate = registrationDate.Date,
                RegistrationNo = registrationNo,
                NationalId = nationalId,
                EconomicCode = economicCode,
                RegistrationCountryId = country,
                RegistrationRegionId = (short)dto.RegistrationRegionId!.Value,
                RegistrationCityId = (int)dto.RegistrationCityId!.Value,
                IsActive = true,
            };
            var nameHistory = new NameHistory
            {
                Id = Guid.CreateVersion7(),
                CompanyId = company.Id,
                StartDate = registrationDate.Date,
                EndDate = null,
                IsActive = true,
            };
            var given = names.Select(n => (Language: (short)n.LanguageId!.Value, Name: n.Name!.Trim())).ToList();

            await _companies.AddAsync(company, false);
            await _translations.AddRangeAsync(
                given.Select(n => new Translation { CompanyId = company.Id, LanguageId = n.Language, Name = n.Name }), false);
            await _nameHistories.AddAsync(nameHistory, false);
            await _nameHistoryTranslations.AddRangeAsync(
                given.Select(n => new NameHistoryTranslation { NameHistoryId = nameHistory.Id, LanguageId = n.Language, Name = n.Name }), false);

            try
            {
                // One context serves every repository in the request, so this saves all four in one transaction.
                await _companies.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ConflictCodeFor(ex) is { } code)
            {
                // A concurrent create took a key after the checks above.
                throw Refused(409, code);
            }

            return new CompanyUnlinkedAddResultDto { Id = company.Id, Created = true };
        }

        public async Task<CompanyNamesResultDto> NamesByIdsAsync(IReadOnlyCollection<Guid>? ids)
        {
            var requested = ids ?? Array.Empty<Guid>();
            // The cap counts the ids as sent, so a caller cannot pass more by repeating ids.
            if (requested.Count > NamesByIdsMax)
                throw Refused(400, CompanyCustomerCodes.TooManyIds);

            var wanted = requested.Where(id => id != Guid.Empty).Distinct().ToList();
            if (wanted.Count == 0)
                return new CompanyNamesResultDto();

            var companies = (await _companies.ToListAsync(c => wanted.Contains(c.Id) && c.DeletedAt == null)).ToList();
            var found = companies.Select(c => c.Id).ToList();
            var names = found.Count == 0
                ? new List<Translation>()
                : (await _translations.ToListAsync(t => found.Contains(t.CompanyId) && t.DeletedAt == null)).ToList();

            // In the order the ids were asked for.
            var byId = companies.ToDictionary(c => c.Id);
            return new CompanyNamesResultDto
            {
                Companies = wanted.Where(byId.ContainsKey).Select(id => new CompanyNamesDto
                {
                    Id = id,
                    NationalId = byId[id].NationalId,
                    Names = names.Where(t => t.CompanyId == id).OrderBy(t => t.LanguageId)
                        .Select(t => new CompanyCustomerNameDto { LanguageId = t.LanguageId, Name = t.Name })
                        .ToList(),
                }).ToList(),
            };
        }

        /// <summary>
        /// Maps a unique-index violation on the company table to its duplicate code, by index name.
        /// Null when the failure is anything else.
        /// </summary>
        public static string? ConflictCodeFor(Exception exception)
        {
            for (var e = exception; e != null; e = e.InnerException)
            {
                var message = e.Message ?? string.Empty;
                if (message.Contains("UX_Company_NationalId_Country", StringComparison.Ordinal)) return CompanyCustomerCodes.DuplicateNationalId;
                if (message.Contains("UX_Company_RegistrationNo_Country", StringComparison.Ordinal)) return CompanyCustomerCodes.DuplicateRegistrationNo;
                if (message.Contains("UX_Company_EconomicCode_Country", StringComparison.Ordinal)) return CompanyCustomerCodes.DuplicateEconomicCode;
            }
            return null;
        }

        private static bool IsNationalId(string? value) =>
            value != null && value.Length == 11 && value.All(char.IsAsciiDigit);

        // Registration numbers and economic codes are stored in non-Unicode columns: any character outside
        // printable ASCII (0x20-0x7E), including control characters, would be stored altered, and could then
        // collide with a different value on the unique indexes. Refused rather than stored.
        private static bool IsPrintableAscii(string value) =>
            value.All(c => c >= ' ' && c <= '~');

        // Persian and Latin names only, one each, none blank, none over the column length.
        private static bool NamesAreValid(List<CompanyCustomerNameInputDto> names)
        {
            var seen = new HashSet<int>();
            foreach (var name in names)
            {
                if (name == null || name.LanguageId is not (Persian or English) || !seen.Add(name.LanguageId.Value))
                    return false;
                var text = name.Name?.Trim();
                if (string.IsNullOrEmpty(text) || text.Length > NameMax)
                    return false;
            }
            return true;
        }

        private static CompanyCustomerRefusedException Refused(int status, string code) => new(status, code);
    }
}
