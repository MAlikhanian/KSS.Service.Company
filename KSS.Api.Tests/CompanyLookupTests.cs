using System.Linq.Expressions;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using KSS.Api.Controller;
using KSS.Data.DbContexts;
using KSS.Dto;
using KSS.Entity;
using KSS.Helper.Authorization;
using KSS.Helper.CustomAttribute;
using KSS.Repository.IRepository;
using KSS.Repository.Repository;
using KSS.Service.IService;
using KSS.Service.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace KSS.Api.Tests
{
    /// <summary>In-memory rows for one repository: reads through the caller's predicate, writes recorded.</summary>
    public class RowStore<T> : DispatchProxy where T : class
    {
        public List<T> Rows { get; } = new();
        public List<T> Added { get; } = new();
        public int Reads { get; private set; }
        public int Saves { get; private set; }
        public Exception? SaveFailure { get; set; }

        public static (TRepository Repository, RowStore<T> State) Make<TRepository>() where TRepository : class
        {
            var proxy = Create<TRepository, RowStore<T>>();
            return (proxy, (RowStore<T>)(object)proxy);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "ToListAsync" when args!.Length == 1 && args[0] is LambdaExpression filter:
                    Reads++;
                    return Task.FromResult<IEnumerable<T>>(Rows.AsQueryable().Where((Expression<Func<T, bool>>)filter).ToList());
                case "AddAsync" when args!.Length == 2 && args[0] is T item && args[1] is false:
                    Added.Add(item);
                    return Task.CompletedTask;
                case "AddRangeAsync" when args!.Length == 2 && args[0] is IEnumerable<T> items && args[1] is false:
                    Added.AddRange(items);
                    return Task.CompletedTask;
                case "SaveChangesAsync" when args!.Length == 0:
                    Saves++;
                    return SaveFailure == null ? Task.CompletedTask : Task.FromException(SaveFailure);
                default:
                    throw new NotSupportedException("Unexpected repository call: " + method.Name);
            }
        }
    }

    /// <summary>
    /// Company lookup and creation for case filing: an exact national-code lookup across all companies,
    /// and a create that writes the company and its names only, refusing (never defaulting) a missing
    /// field, and answering each collision with the code the caller acts on.
    /// </summary>
    public class CompanyLookupTests
    {
        private const string Code = "10100000000";
        private const short Iran = 1;
        private const short Elsewhere = 2;
        private static readonly DateTime Deleted = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private sealed class Setup
        {
            public RowStore<Company> Companies { get; }
            public RowStore<Translation> Translations { get; }
            public RowStore<NameHistory> NameHistories { get; }
            public RowStore<NameHistoryTranslation> NameHistoryTranslations { get; }
            public RowStore<LegalForm> LegalForms { get; }
            public CompanyLookupService Service { get; }

            public Setup()
            {
                var (companies, companyRows) = RowStore<Company>.Make<ICompanyRepository>();
                var (translations, translationRows) = RowStore<Translation>.Make<ITranslationRepository>();
                var (histories, historyRows) = RowStore<NameHistory>.Make<INameHistoryRepository>();
                var (historyNames, historyNameRows) = RowStore<NameHistoryTranslation>.Make<INameHistoryTranslationRepository>();
                var (legalForms, legalFormRows) = RowStore<LegalForm>.Make<ILegalFormRepository>();
                Companies = companyRows;
                Translations = translationRows;
                NameHistories = historyRows;
                NameHistoryTranslations = historyNameRows;
                LegalForms = legalFormRows;
                LegalForms.Rows.Add(new LegalForm { Id = 1, Code = "LLC", IsActive = true });
                LegalForms.Rows.Add(new LegalForm { Id = 2, Code = "OLD", IsActive = true, DeletedAt = Deleted });
                LegalForms.Rows.Add(new LegalForm { Id = 3, Code = "OFF", IsActive = false });
                Service = new CompanyLookupService(companies, translations, histories, historyNames, legalForms);
            }

            public int Writes => Companies.Added.Count + Translations.Added.Count + NameHistories.Added.Count
                + NameHistoryTranslations.Added.Count + Companies.Saves;

            public CompanyLookupController Controller(string? tenantHeader = null)
            {
                var http = new DefaultHttpContext();
                if (tenantHeader != null) http.Request.Headers["X-Company-Id"] = tenantHeader;
                return new CompanyLookupController(Service) { ControllerContext = new ControllerContext { HttpContext = http } };
            }
        }

        private static Company CompanyRow(string nationalId, short country, string registrationNo = "R-1", string economicCode = "E-1", DateTime? deleted = null) => new()
        {
            Id = Guid.CreateVersion7(), NationalId = nationalId, RegistrationCountryId = country, RegistrationNo = registrationNo,
            EconomicCode = economicCode, LegalFormId = 1, RegistrationDate = new DateTime(2001, 5, 1), RegistrationRegionId = 8,
            RegistrationCityId = 301, IsActive = true, DeletedAt = deleted,
        };

        private static CompanyUnlinkedAddDto Valid() => new()
        {
            NationalId = Code, LegalFormId = 1, RegistrationDate = "2001-05-01", RegistrationNo = "R-100", EconomicCode = "E-100",
            RegistrationCountryId = Iran, RegistrationRegionId = 8, RegistrationCityId = 301,
            Names = new() { new() { LanguageId = 12, Name = "نام شرکت" }, new() { LanguageId = 10, Name = "Company" } },
        };

        private static async Task<string> RefusedCode(Func<Task> call, int status)
        {
            var refused = await Assert.ThrowsAsync<CompanyCustomerRefusedException>(call);
            Assert.Equal(status, refused.Status);
            return refused.Code;
        }

        // ── The exact national-code lookup ──────────────────────────────────────────

        [Fact]
        public async Task The_lookup_returns_the_create_form_fields_and_the_live_names()
        {
            var s = new Setup();
            var company = CompanyRow(Code, Iran, "R-9", "E-9");
            s.Companies.Rows.Add(company);
            s.Translations.Rows.Add(new Translation { CompanyId = company.Id, LanguageId = 12, Name = "فارسی" });
            s.Translations.Rows.Add(new Translation { CompanyId = company.Id, LanguageId = 10, Name = "Latin" });
            s.Translations.Rows.Add(new Translation { CompanyId = company.Id, LanguageId = 11, Name = "gone", DeletedAt = Deleted });

            var result = await s.Service.FindByNationalIdAsync(Code);

            Assert.True(result.Found);
            var c = result.Company!;
            Assert.Equal((company.Id, Code, (byte)1, "2001-05-01", "R-9", "E-9", Iran, (short)8, 301, true),
                (c.Id, c.NationalId, c.LegalFormId, c.RegistrationDate, c.RegistrationNo, c.EconomicCode, c.RegistrationCountryId, c.RegistrationRegionId, c.RegistrationCityId, c.IsActive));
            Assert.Equal(new[] { (10, "Latin"), (12, "فارسی") }, c.Names.Select(n => ((int)n.LanguageId, n.Name)));
        }

        [Fact]
        public async Task A_miss_is_found_false_and_a_deleted_company_is_invisible()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Iran, deleted: Deleted));

            var result = await s.Service.FindByNationalIdAsync(Code);

            Assert.False(result.Found);
            Assert.Null(result.Company);
        }

        [Fact]
        public async Task Two_live_companies_with_the_code_are_refused_never_listed()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Iran, "R-1", "E-1"));
            s.Companies.Rows.Add(CompanyRow(Code, Elsewhere, "R-2", "E-2"));

            Assert.Equal(CompanyCustomerCodes.DuplicateNationalId, await RefusedCode(() => s.Service.FindByNationalIdAsync(Code), 409));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("1010000000")]
        [InlineData("101000000000")]
        [InlineData("1010000000a")]
        [InlineData(" 1010000000")]
        [InlineData("۱۰۱۰۰۰۰۰۰۰۰")]
        public async Task A_malformed_code_is_refused_before_any_read(string? code)
        {
            var s = new Setup();

            Assert.Equal(CompanyCustomerCodes.InvalidNationalId, await RefusedCode(() => s.Service.FindByNationalIdAsync(code), 400));
            Assert.Equal(0, s.Companies.Reads);
        }

        // ── The create ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task A_valid_create_writes_the_company_its_names_and_its_first_name_period_in_one_save()
        {
            var s = new Setup();

            var result = await s.Service.AddUnlinkedAsync(Valid());

            var company = Assert.Single(s.Companies.Added);
            Assert.True(result.Created);
            Assert.Equal(company.Id, result.Id);
            Assert.NotEqual(Guid.Empty, company.Id);
            Assert.Equal((Code, (byte)1, new DateTime(2001, 5, 1), "R-100", "E-100", Iran, (short)8, 301, true),
                (company.NationalId, company.LegalFormId, company.RegistrationDate, company.RegistrationNo, company.EconomicCode,
                 company.RegistrationCountryId, company.RegistrationRegionId, company.RegistrationCityId, company.IsActive));
            Assert.Equal(new[] { (12, "نام شرکت"), (10, "Company") }, s.Translations.Added.Select(t => ((int)t.LanguageId, t.Name)));
            Assert.All(s.Translations.Added, t => Assert.Equal(company.Id, t.CompanyId));
            var period = Assert.Single(s.NameHistories.Added);
            Assert.Equal((company.Id, new DateTime(2001, 5, 1), (DateTime?)null), (period.CompanyId, period.StartDate, period.EndDate));
            Assert.Equal(new[] { (12, "نام شرکت"), (10, "Company") }, s.NameHistoryTranslations.Added.Select(t => ((int)t.LanguageId, t.Name)));
            Assert.All(s.NameHistoryTranslations.Added, t => Assert.Equal(period.Id, t.NameHistoryId));
            Assert.Equal(1, s.Companies.Saves);
        }

        [Fact]
        public async Task Printable_ascii_punctuation_and_spaces_are_accepted_in_the_registration_fields()
        {
            var s = new Setup();
            var dto = Valid();
            dto.RegistrationNo = "R-12/3 A.b";
            dto.EconomicCode = "~E_1 (x)";

            await s.Service.AddUnlinkedAsync(dto);

            var company = Assert.Single(s.Companies.Added);
            Assert.Equal(("R-12/3 A.b", "~E_1 (x)"), (company.RegistrationNo, company.EconomicCode));
        }

        [Fact]
        public async Task A_latin_name_alone_is_enough_and_is_what_the_lookup_returns()
        {
            var s = new Setup();
            var dto = Valid();
            dto.Names = new() { new() { LanguageId = 10, Name = "Company" } };

            await s.Service.AddUnlinkedAsync(dto);

            var company = Assert.Single(s.Companies.Added);
            Assert.Equal(new[] { (10, "Company") }, s.Translations.Added.Select(t => ((int)t.LanguageId, t.Name)));
            Assert.Equal(new[] { (10, "Company") }, s.NameHistoryTranslations.Added.Select(t => ((int)t.LanguageId, t.Name)));
            Assert.Single(s.NameHistories.Added);

            // What the lookup then reports for the same company: its one name.
            s.Companies.Rows.Add(company);
            s.Translations.Rows.AddRange(s.Translations.Added);
            var found = await s.Service.FindByNationalIdAsync(company.NationalId);
            Assert.Equal(new[] { (10, "Company") }, found.Company!.Names.Select(n => ((int)n.LanguageId, n.Name)));
        }

        [Fact]
        public async Task The_latin_name_is_optional()
        {
            var s = new Setup();
            var dto = Valid();
            dto.Names = new() { new() { LanguageId = 12, Name = "نام" } };

            await s.Service.AddUnlinkedAsync(dto);

            Assert.Equal(new short[] { 12 }, s.Translations.Added.Select(t => t.LanguageId));
        }

        public static IEnumerable<object[]> MissingFields() => new[]
        {
            new object[] { "national id absent", (Action<CompanyUnlinkedAddDto>)(d => d.NationalId = null) },
            new object[] { "national id blank", (Action<CompanyUnlinkedAddDto>)(d => d.NationalId = "  ") },
            new object[] { "legal form absent", (Action<CompanyUnlinkedAddDto>)(d => d.LegalFormId = null) },
            new object[] { "legal form zero", (Action<CompanyUnlinkedAddDto>)(d => d.LegalFormId = 0) },
            new object[] { "registration date absent", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationDate = null) },
            new object[] { "registration no blank", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationNo = " ") },
            new object[] { "economic code absent", (Action<CompanyUnlinkedAddDto>)(d => d.EconomicCode = null) },
            new object[] { "country zero", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationCountryId = 0) },
            new object[] { "country absent", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationCountryId = null) },
            new object[] { "province zero", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationRegionId = 0) },
            new object[] { "city absent", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationCityId = null) },
            new object[] { "no names", (Action<CompanyUnlinkedAddDto>)(d => d.Names = null) },
            new object[] { "an empty names list", (Action<CompanyUnlinkedAddDto>)(d => d.Names = new()) },
            new object[] { "only a blank persian name", (Action<CompanyUnlinkedAddDto>)(d => d.Names = new() { new() { LanguageId = 12, Name = "   " } }) },
            new object[] { "only a blank latin name", (Action<CompanyUnlinkedAddDto>)(d => d.Names = new() { new() { LanguageId = 10, Name = "" } }) },
        };

        [Theory]
        [MemberData(nameof(MissingFields))]
        public async Task A_missing_required_field_is_refused_and_nothing_is_written(string _, Action<CompanyUnlinkedAddDto> strip)
        {
            var s = new Setup();
            var dto = Valid();
            strip(dto);

            Assert.Equal(CompanyCustomerCodes.FieldsRequired, await RefusedCode(() => s.Service.AddUnlinkedAsync(dto), 400));
            Assert.Equal(0, s.Writes);
        }

        public static IEnumerable<object[]> InvalidFields() => new[]
        {
            new object[] { "date not yyyy-MM-dd", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationDate = "2001-5-1") },
            new object[] { "date in another form", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationDate = "01/05/2001") },
            new object[] { "registration no over 30", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationNo = new string('1', 31)) },
            new object[] { "economic code over 20", (Action<CompanyUnlinkedAddDto>)(d => d.EconomicCode = new string('1', 21)) },
            new object[] { "name over 150", (Action<CompanyUnlinkedAddDto>)(d => d.Names![0].Name = new string('ن', 151)) },
            new object[] { "unknown language", (Action<CompanyUnlinkedAddDto>)(d => d.Names!.Add(new() { LanguageId = 11, Name = "x" })) },
            new object[] { "language twice", (Action<CompanyUnlinkedAddDto>)(d => d.Names!.Add(new() { LanguageId = 12, Name = "دیگر" })) },
            new object[] { "blank latin name", (Action<CompanyUnlinkedAddDto>)(d => d.Names![1].Name = " ") },
            new object[] { "negative country", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationCountryId = -1) },
            new object[] { "country out of range", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationCountryId = 40000) },
            new object[] { "city out of range", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationCityId = 3_000_000_000L) },
            // Registration no and economic code: printable ASCII only, the backstop for non-Unicode columns.
            new object[] { "registration no in Persian digits", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationNo = "۱۲۳۴") },
            new object[] { "registration no with an Arabic letter", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationNo = "R-ب1") },
            new object[] { "registration no with a no-break space inside", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationNo = "R\u00A01") },
            new object[] { "registration no with DEL", (Action<CompanyUnlinkedAddDto>)(d => d.RegistrationNo = "R\u007F1") },
            new object[] { "economic code in Arabic-Indic digits", (Action<CompanyUnlinkedAddDto>)(d => d.EconomicCode = "٤١١١") },
            new object[] { "economic code with a control character inside", (Action<CompanyUnlinkedAddDto>)(d => d.EconomicCode = "E\u00011") },
        };

        [Theory]
        [MemberData(nameof(InvalidFields))]
        public async Task An_invalid_field_is_refused_and_nothing_is_written(string _, Action<CompanyUnlinkedAddDto> spoil)
        {
            var s = new Setup();
            var dto = Valid();
            spoil(dto);

            Assert.Equal(CompanyCustomerCodes.FieldsInvalid, await RefusedCode(() => s.Service.AddUnlinkedAsync(dto), 400));
            Assert.Equal(0, s.Writes);
        }

        [Theory]
        [InlineData("1010000000")]
        [InlineData("1010000000x")]
        [InlineData("۱۰۱۰۰۰۰۰۰۰۰")]
        public async Task A_malformed_national_code_is_refused_on_create(string code)
        {
            var s = new Setup();
            var dto = Valid();
            dto.NationalId = code;

            Assert.Equal(CompanyCustomerCodes.InvalidNationalId, await RefusedCode(() => s.Service.AddUnlinkedAsync(dto), 400));
            Assert.Equal(0, s.Writes);
        }

        [Theory]
        [InlineData(9)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(300)]
        public async Task A_legal_form_that_is_absent_deleted_or_inactive_is_refused(int legalForm)
        {
            var s = new Setup();
            var dto = Valid();
            dto.LegalFormId = legalForm;

            Assert.Equal(CompanyCustomerCodes.InvalidLegalForm, await RefusedCode(() => s.Service.AddUnlinkedAsync(dto), 400));
            Assert.Equal(0, s.Writes);
        }

        [Fact]
        public async Task A_live_company_holding_the_code_in_any_country_is_a_duplicate()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Elsewhere, "R-1", "E-1"));

            Assert.Equal(CompanyCustomerCodes.DuplicateNationalId, await RefusedCode(() => s.Service.AddUnlinkedAsync(Valid()), 409));
            Assert.Equal(0, s.Writes);
        }

        [Fact]
        public async Task A_deleted_company_holding_the_code_in_the_same_country_has_its_own_code()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Iran, "R-1", "E-1", deleted: Deleted));

            Assert.Equal(CompanyCustomerCodes.NationalIdHeldByDeletedCompany, await RefusedCode(() => s.Service.AddUnlinkedAsync(Valid()), 409));
            Assert.Equal(0, s.Writes);
        }

        [Fact]
        public async Task A_deleted_company_holding_the_code_in_another_country_does_not_block()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Elsewhere, "R-1", "E-1", deleted: Deleted));

            var result = await s.Service.AddUnlinkedAsync(Valid());

            Assert.True(result.Created);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_registration_no_taken_in_the_same_country_is_refused_live_or_deleted(bool deleted)
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow("20200000000", Iran, "R-100", "E-1", deleted: deleted ? Deleted : null));

            Assert.Equal(CompanyCustomerCodes.DuplicateRegistrationNo, await RefusedCode(() => s.Service.AddUnlinkedAsync(Valid()), 409));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task An_economic_code_taken_in_the_same_country_is_refused_live_or_deleted(bool deleted)
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow("20200000000", Iran, "R-1", "E-100", deleted: deleted ? Deleted : null));

            Assert.Equal(CompanyCustomerCodes.DuplicateEconomicCode, await RefusedCode(() => s.Service.AddUnlinkedAsync(Valid()), 409));
        }

        [Fact]
        public async Task The_same_registration_no_and_economic_code_in_another_country_do_not_block()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow("20200000000", Elsewhere, "R-100", "E-100"));

            Assert.True((await s.Service.AddUnlinkedAsync(Valid())).Created);
        }

        // The rule the caller relies on: it looks up again only on DUPLICATE_NATIONAL_ID, so that code must
        // be returned exactly when the lookup would find the company (or refuse it as ambiguous).
        public static IEnumerable<object[]> HolderStates() => new[]
        {
            new object[] { "nobody", Array.Empty<(short, bool)>() },
            new object[] { "live, same country", new[] { (Iran, false) } },
            new object[] { "live, other country", new[] { (Elsewhere, false) } },
            new object[] { "deleted, same country", new[] { (Iran, true) } },
            new object[] { "deleted, other country", new[] { (Elsewhere, true) } },
            new object[] { "two live", new[] { (Elsewhere, false), ((short)3, false) } },
            new object[] { "live elsewhere and deleted here", new[] { (Elsewhere, false), (Iran, true) } },
        };

        [Theory]
        [MemberData(nameof(HolderStates))]
        public async Task The_create_reports_a_duplicate_code_exactly_when_the_lookup_would_find_one(string _, (short Country, bool Deleted)[] holders)
        {
            var s = new Setup();
            var n = 0;
            foreach (var (country, deleted) in holders)
                s.Companies.Rows.Add(CompanyRow(Code, country, "R-" + n, "E-" + n++, deleted: deleted ? Deleted : null));

            bool lookupFinds;
            try { lookupFinds = (await s.Service.FindByNationalIdAsync(Code)).Found; }
            catch (CompanyCustomerRefusedException refused) when (refused.Code == CompanyCustomerCodes.DuplicateNationalId) { lookupFinds = true; }

            string? createCode = null;
            try { await s.Service.AddUnlinkedAsync(Valid()); }
            catch (CompanyCustomerRefusedException refused) { createCode = refused.Code; }

            Assert.Equal(lookupFinds, createCode == CompanyCustomerCodes.DuplicateNationalId);
        }

        [Theory]
        [InlineData("UX_Company_NationalId_Country", CompanyCustomerCodes.DuplicateNationalId)]
        [InlineData("UX_Company_RegistrationNo_Country", CompanyCustomerCodes.DuplicateRegistrationNo)]
        [InlineData("UX_Company_EconomicCode_Country", CompanyCustomerCodes.DuplicateEconomicCode)]
        public async Task A_create_that_loses_a_race_is_answered_with_the_same_duplicate_code(string index, string code)
        {
            var s = new Setup();
            s.Companies.SaveFailure = new DbUpdateException("save failed", new Exception(
                $"Cannot insert duplicate key row in object 'dbo.Company' with unique index '{index}'. The duplicate key value is (1, x)."));

            Assert.Equal(code, await RefusedCode(() => s.Service.AddUnlinkedAsync(Valid()), 409));
        }

        [Fact]
        public async Task Any_other_save_failure_is_not_turned_into_a_duplicate()
        {
            var s = new Setup();
            s.Companies.SaveFailure = new DbUpdateException("save failed", new Exception("Arithmetic overflow."));

            await Assert.ThrowsAsync<DbUpdateException>(() => s.Service.AddUnlinkedAsync(Valid()));
        }

        [Fact]
        public void The_create_cannot_write_an_access_grant_or_an_ownership_link()
        {
            // The service is given only the company, name, name-history and legal-form repositories.
            var parameters = typeof(CompanyLookupService).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToArray();

            Assert.Equal(new[] { typeof(ICompanyRepository), typeof(ITranslationRepository), typeof(INameHistoryRepository),
                                 typeof(INameHistoryTranslationRepository), typeof(ILegalFormRepository) }, parameters);
        }

        // ── The route ──────────────────────────────────────────────────────────────

        [Fact]
        public void Every_action_and_the_class_carry_the_case_filing_permission_on_a_plain_controller()
        {
            var controller = typeof(CompanyLookupController);
            var policy = HasPermissionAttribute.PolicyPrefix + "CustomerRisk.Case.Modify";

            Assert.Equal(policy, Assert.Single(controller.GetCustomAttributes<HasPermissionAttribute>(inherit: true)).Policy);
            var actions = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.Equal(new[] { "AddUnlinked", "FindByNationalId" }, actions.Select(a => a.Name).OrderBy(x => x, StringComparer.Ordinal));
            foreach (var action in actions)
            {
                Assert.Equal(policy, Assert.Single(action.GetCustomAttributes<HasPermissionAttribute>(inherit: true)).Policy);
                Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
                Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
            }
            Assert.Empty(controller.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
            Assert.Null(controller.GetCustomAttribute<PermissionGroupAttribute>(inherit: true));
            Assert.False(controller.BaseType is { IsGenericType: true } b && b.GetGenericTypeDefinition() == typeof(BaseController<,,,>));
            Assert.Equal("Api/CompanyLookup", controller.GetCustomAttribute<RouteAttribute>()!.Template);
        }

        private static ClaimsPrincipal Anonymous() => new(new ClaimsIdentity());
        private static ClaimsPrincipal SignedIn(params string[] permissions) => new(new ClaimsIdentity(
            new[] { new Claim("personId", Guid.NewGuid().ToString()) }.Concat(permissions.Select(p => new Claim("permission", p))), "Bearer"));

        public static IEnumerable<object[]> Callers() => new[]
        {
            new object[] { "no token", Anonymous(), false },
            new object[] { "signed in, no permission", SignedIn(), false },
            new object[] { "signed in, company permissions only", SignedIn("Company.Information.Modify", "Company.Information.Read"), false },
            new object[] { "signed in, the permission in another case", SignedIn("customerrisk.case.modify"), false },
            new object[] { "signed in, case read only", SignedIn("CustomerRisk.Case.Read"), false },
            new object[] { "signed in, the case-filing permission", SignedIn("CustomerRisk.Case.Modify"), true },
        };

        [Theory]
        [MemberData(nameof(Callers))]
        public async Task The_application_authorization_admits_only_a_caller_with_the_case_filing_permission(string _, ClaimsPrincipal caller, bool admitted)
        {
            using var provider = ApplicationServices();
            var policies = provider.GetRequiredService<IAuthorizationPolicyProvider>();
            var authorization = provider.GetRequiredService<IAuthorizationService>();
            var controller = typeof(CompanyLookupController);

            foreach (var action in new[] { nameof(CompanyLookupController.FindByNationalId), nameof(CompanyLookupController.AddUnlinked) })
            {
                var data = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                    .Concat(controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
                var policy = await AuthorizationPolicy.CombineAsync(policies, data);
                var result = await authorization.AuthorizeAsync(caller, null, policy!);
                Assert.True(result.Succeeded == admitted, action + (admitted ? " refused an admitted caller" : " admitted a refused caller"));
            }
        }

        [Fact]
        public async Task The_tenant_header_does_not_change_the_lookup()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Iran));

            var plain = await s.Controller().FindByNationalId(new CompanyNationalIdLookupRequestDto { NationalId = Code });
            var withHeader = await s.Controller(Guid.NewGuid().ToString()).FindByNationalId(new CompanyNationalIdLookupRequestDto { NationalId = Code });

            var a = Assert.IsType<CompanyLookupResultDto>(Assert.IsType<OkObjectResult>(plain).Value);
            var b = Assert.IsType<CompanyLookupResultDto>(Assert.IsType<OkObjectResult>(withHeader).Value);
            Assert.True(a.Found && b.Found && a.Company!.Id == b.Company!.Id);
        }

        [Fact]
        public async Task Every_refusal_answers_with_its_status_and_a_message_code()
        {
            var s = new Setup();
            s.Companies.Rows.Add(CompanyRow(Code, Iran));

            async Task Expect(Task<IActionResult> call, int status, string code)
            {
                var result = Assert.IsType<ObjectResult>(await call);
                Assert.Equal(status, result.StatusCode);
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
                Assert.Equal(code, json.RootElement.GetProperty("message").GetString());
            }

            await Expect(s.Controller().AddUnlinked(Valid()), 409, CompanyCustomerCodes.DuplicateNationalId);
            await Expect(s.Controller().AddUnlinked(null), 400, CompanyCustomerCodes.FieldsInvalid);
            await Expect(s.Controller().FindByNationalId(null), 400, CompanyCustomerCodes.InvalidNationalId);
            await Expect(s.Controller().FindByNationalId(new CompanyNationalIdLookupRequestDto { NationalId = "1" }), 400, CompanyCustomerCodes.InvalidNationalId);

            var unbound = s.Controller();
            unbound.ModelState.AddModelError("legalFormId", "not a number");
            await Expect(unbound.AddUnlinked(new CompanyUnlinkedAddDto()), 400, CompanyCustomerCodes.FieldsInvalid);
        }

        [Fact]
        public async Task The_lookup_query_is_keyed_on_the_code_and_live_rows_only_in_sql()
        {
            var capture = new CommandCapture();
            using var db = new MainDbContext(new DbContextOptionsBuilder<MainDbContext>()
                .UseSqlServer("Server=database.not.available.invalid;Database=none;Encrypt=False")
                .AddInterceptors(new NoOpenConnection(), capture).Options, new HttpContextAccessor());
            var service = new CompanyLookupService(new CompanyRepository(db), new TranslationRepository(db),
                new NameHistoryRepository(db), new NameHistoryTranslationRepository(db), new LegalFormRepository(db));

            try { await service.FindByNationalIdAsync(Code); } catch (InvalidOperationException) { }

            var sql = capture.Commands.FirstOrDefault() ?? "(no command sent)";
            Assert.True(sql.Contains("FROM [dbo].[Company]") && sql.Contains("[NationalId] = ") && sql.Contains("[DeletedAt] IS NULL")
                        && sql.Contains(Code) && !sql.Contains("[Access]") && !sql.Contains("[RoleAccess]"),
                "The lookup query is not an exact, live-only match on the code:\n" + sql);
        }

        [Fact]
        public void The_response_json_uses_the_contract_field_names()
        {
            // The application's own MVC serializer settings, as the response is written on the wire.
            var options = ApplicationJsonOptions();
            string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();

            using var found = JsonDocument.Parse(JsonSerializer.Serialize(new CompanyLookupResultDto
            {
                Found = true,
                Company = new CompanyCustomerDto { Names = { new CompanyCustomerNameDto { LanguageId = 12, Name = "n" } } },
            }, options));
            Assert.Equal(new[] { "company", "found" }, Keys(found.RootElement));
            Assert.Equal(new[] { "economicCode", "id", "isActive", "legalFormId", "names", "nationalId", "registrationCityId",
                                 "registrationCountryId", "registrationDate", "registrationNo", "registrationRegionId" },
                Keys(found.RootElement.GetProperty("company")));
            Assert.Equal(new[] { "languageId", "name" }, Keys(found.RootElement.GetProperty("company").GetProperty("names")[0]));

            using var missed = JsonDocument.Parse(JsonSerializer.Serialize(new CompanyLookupResultDto(), options));
            Assert.Equal(JsonValueKind.Null, missed.RootElement.GetProperty("company").ValueKind);

            using var created = JsonDocument.Parse(JsonSerializer.Serialize(new CompanyUnlinkedAddResultDto { Created = true }, options));
            Assert.Equal(new[] { "created", "id" }, Keys(created.RootElement));
        }

        [Fact]
        public void The_request_json_binds_from_the_contract_field_names()
        {
            var dto = JsonSerializer.Deserialize<CompanyUnlinkedAddDto>(
                "{\"nationalId\":\"10100000000\",\"legalFormId\":1,\"registrationDate\":\"2001-05-01\",\"registrationNo\":\"R\"," +
                "\"economicCode\":\"E\",\"registrationCountryId\":1,\"registrationRegionId\":8,\"registrationCityId\":301," +
                "\"names\":[{\"languageId\":12,\"name\":\"n\"}]}", ApplicationJsonOptions())!;

            Assert.Equal(("10100000000", 1, "2001-05-01", "R", "E", 1, 8, 301L, 12, "n"),
                (dto.NationalId, dto.LegalFormId, dto.RegistrationDate, dto.RegistrationNo, dto.EconomicCode, dto.RegistrationCountryId,
                 dto.RegistrationRegionId, dto.RegistrationCityId, dto.Names![0].LanguageId, dto.Names[0].Name));
        }

        [Fact]
        public void The_application_registration_resolves_the_service()
        {
            using var provider = ApplicationServices();
            using var scope = provider.CreateScope();

            Assert.IsType<CompanyLookupService>(scope.ServiceProvider.GetRequiredService<ICompanyLookupService>());

            // The create's single save covers all four tables only because every repository in the request
            // shares one context.
            object ContextOf(object repository)
            {
                for (var type = repository.GetType(); type != null; type = type.BaseType)
                {
                    var field = type.GetField("_dbContext", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (field != null) return field.GetValue(repository)!;
                }
                throw new InvalidOperationException("No context field on " + repository.GetType().Name);
            }
            var shared = ContextOf(scope.ServiceProvider.GetRequiredService<ICompanyRepository>());
            Assert.Same(shared, ContextOf(scope.ServiceProvider.GetRequiredService<ITranslationRepository>()));
            Assert.Same(shared, ContextOf(scope.ServiceProvider.GetRequiredService<INameHistoryRepository>()));
            Assert.Same(shared, ContextOf(scope.ServiceProvider.GetRequiredService<INameHistoryTranslationRepository>()));
            Assert.Same(shared, ContextOf(scope.ServiceProvider.GetRequiredService<ILegalFormRepository>()));
        }

        private static JsonSerializerOptions ApplicationJsonOptions()
        {
            using var provider = ApplicationServices();
            return provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;
        }

        private static ServiceProvider ApplicationServices()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Type"] = "Negotiate",
                ["ConnectionStrings:DefaultConnection"] = "Server=database.not.available.invalid;Database=none;Encrypt=False",
                ["Services:Person:BaseUrl"] = "http://person.not.available.invalid/",
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            new Startup(configuration).ConfigureServices(services);
            return services.BuildServiceProvider();
        }
    }
}
