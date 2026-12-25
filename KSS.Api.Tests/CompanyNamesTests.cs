using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using KSS.Api.Controller;
using KSS.Data.DbContexts;
using KSS.Dto;
using KSS.Entity;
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
    /// <summary>
    /// Company names by exact id: exact ids only, at most 100 per call, live companies and live names only,
    /// repeated ids once, in the order asked for. Gated on its own permission.
    /// </summary>
    public class CompanyNamesTests
    {
        private static readonly DateTime Deleted = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private sealed class Setup
        {
            public RowStore<Company> Companies { get; }
            public RowStore<Translation> Translations { get; }
            public CompanyLookupService Service { get; }

            public Setup()
            {
                var (companies, companyRows) = RowStore<Company>.Make<ICompanyRepository>();
                var (translations, translationRows) = RowStore<Translation>.Make<ITranslationRepository>();
                var (histories, _) = RowStore<NameHistory>.Make<INameHistoryRepository>();
                var (historyNames, _) = RowStore<NameHistoryTranslation>.Make<INameHistoryTranslationRepository>();
                var (legalForms, _) = RowStore<LegalForm>.Make<ILegalFormRepository>();
                Companies = companyRows;
                Translations = translationRows;
                Service = new CompanyLookupService(companies, translations, histories, historyNames, legalForms);
            }

            public int Reads => Companies.Reads + Translations.Reads;

            public Company Add(string nationalId, DateTime? deleted = null, params (short Language, string Name, bool Deleted)[] names)
            {
                var company = new Company { Id = Guid.CreateVersion7(), NationalId = nationalId, RegistrationNo = "R", EconomicCode = "E", DeletedAt = deleted };
                Companies.Rows.Add(company);
                foreach (var (language, name, gone) in names)
                    Translations.Rows.Add(new Translation { CompanyId = company.Id, LanguageId = language, Name = name, DeletedAt = gone ? Deleted : null });
                return company;
            }

            public CompanyNamesController Controller() =>
                new(Service) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        }

        [Fact]
        public async Task Returns_each_live_company_asked_for_with_its_live_names_in_the_order_asked()
        {
            var s = new Setup();
            var a = s.Add("10100000001", null, (12, "الف", false), (10, "A", false), (11, "gone", true));
            var b = s.Add("10100000002", null, (10, "B only", false));
            s.Add("10100000003", null, (12, "not asked", false));

            var result = await s.Service.NamesByIdsAsync(new[] { b.Id, a.Id });

            Assert.Equal(new[] { (b.Id, "10100000002"), (a.Id, "10100000001") }, result.Companies.Select(c => (c.Id, c.NationalId)));
            Assert.Equal(new[] { (10, "B only") }, result.Companies[0].Names.Select(n => ((int)n.LanguageId, n.Name)));
            Assert.Equal(new[] { (10, "A"), (12, "الف") }, result.Companies[1].Names.Select(n => ((int)n.LanguageId, n.Name)));
        }

        [Fact]
        public async Task Unknown_deleted_and_empty_ids_are_absent_and_a_repeated_id_appears_once()
        {
            var s = new Setup();
            var live = s.Add("10100000001", null, (12, "n", false));
            var gone = s.Add("10100000002", Deleted, (12, "n", false));

            var result = await s.Service.NamesByIdsAsync(new[] { live.Id, gone.Id, Guid.NewGuid(), Guid.Empty, live.Id });

            Assert.Equal(new[] { live.Id }, result.Companies.Select(c => c.Id));
        }

        [Fact]
        public async Task A_company_with_no_live_name_is_returned_with_an_empty_names_list()
        {
            var s = new Setup();
            var company = s.Add("10100000001", null, (12, "old", true));

            var result = await s.Service.NamesByIdsAsync(new[] { company.Id });

            Assert.Empty(Assert.Single(result.Companies).Names);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task No_ids_return_no_companies_without_reading(int kind)
        {
            var s = new Setup();
            s.Add("10100000001", null, (12, "n", false));

            var result = await s.Service.NamesByIdsAsync(kind == 0 ? Array.Empty<Guid>() : null);

            Assert.Empty(result.Companies);
            Assert.Equal(0, s.Reads);
        }

        [Fact]
        public async Task One_hundred_ids_are_accepted()
        {
            var s = new Setup();
            var ids = Enumerable.Range(0, 100).Select(i => s.Add((10100000000L + i).ToString(), null, (12, "n" + i, false)).Id).ToList();

            var result = await s.Service.NamesByIdsAsync(ids);

            Assert.Equal(100, result.Companies.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task More_than_one_hundred_ids_are_refused_before_any_read_even_when_repeated(bool repeated)
        {
            var s = new Setup();
            var one = Guid.NewGuid();
            var ids = Enumerable.Range(0, 101).Select(_ => repeated ? one : Guid.NewGuid()).ToList();

            var refused = await Assert.ThrowsAsync<CompanyCustomerRefusedException>(() => s.Service.NamesByIdsAsync(ids));

            Assert.Equal((400, CompanyCustomerCodes.TooManyIds), (refused.Status, refused.Code));
            Assert.Equal(0, s.Reads);
        }

        [Fact]
        public async Task The_query_is_keyed_on_the_ids_and_live_rows_only_in_sql()
        {
            var capture = new CommandCapture();
            using var db = new MainDbContext(new DbContextOptionsBuilder<MainDbContext>()
                .UseSqlServer("Server=database.not.available.invalid;Database=none;Encrypt=False")
                .AddInterceptors(new NoOpenConnection(), capture).Options, new HttpContextAccessor());
            var service = new CompanyLookupService(new CompanyRepository(db), new TranslationRepository(db),
                new NameHistoryRepository(db), new NameHistoryTranslationRepository(db), new LegalFormRepository(db));
            var id = Guid.CreateVersion7();

            try { await service.NamesByIdsAsync(new[] { id }); } catch (InvalidOperationException) { }

            var sql = capture.Commands.FirstOrDefault() ?? "(no command sent)";
            Assert.True(sql.Contains("FROM [dbo].[Company]") && sql.Contains("[Id]") && sql.Contains("[DeletedAt] IS NULL")
                        && sql.Contains("WHERE") && !sql.Contains("[Access]") && !sql.Contains("[RoleAccess]"),
                "The names query is not an exact-id, live-only match:\n" + sql);
        }

        // ── The route ──────────────────────────────────────────────────────────────

        [Fact]
        public void The_class_and_the_action_carry_the_names_permission_on_a_plain_controller()
        {
            var controller = typeof(CompanyNamesController);
            var policy = HasPermissionAttribute.PolicyPrefix + CompanyNamesController.NamesPermission;

            Assert.Equal(policy, Assert.Single(controller.GetCustomAttributes<HasPermissionAttribute>(inherit: true)).Policy);
            var action = Assert.Single(controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
            Assert.Equal("NamesByIds", action.Name);
            Assert.Equal(policy, Assert.Single(action.GetCustomAttributes<HasPermissionAttribute>(inherit: true)).Policy);
            Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
            Assert.Equal("NamesByIds", action.GetCustomAttribute<HttpPostAttribute>()!.Template);
            Assert.Null(controller.GetCustomAttribute<PermissionGroupAttribute>(inherit: true));
            Assert.Equal("Api/CompanyLookup", controller.GetCustomAttribute<RouteAttribute>()!.Template);
        }

        public static IEnumerable<object[]> Callers() => new[]
        {
            new object[] { "no token", Anonymous(), false },
            new object[] { "signed in, no permission", SignedIn(), false },
            new object[] { "signed in, company permissions only", SignedIn("Company.Information.Read"), false },
            new object[] { "signed in, the permission in another case", SignedIn(CompanyNamesController.NamesPermission.ToLowerInvariant()), false },
            new object[] { "signed in, the names permission", SignedIn(CompanyNamesController.NamesPermission), true },
            // Case viewers: the permission is case read, deliberately, so a case reader is admitted.
            new object[] { "signed in, case read", SignedIn("CustomerRisk.Case.Read"), true },
            new object[] { "signed in, case read among others", SignedIn("Company.Information.Read", "CustomerRisk.Case.Read"), true },
            new object[] { "signed in, case filing only", SignedIn("CustomerRisk.Case.Modify"), false },
        };

        [Fact]
        public void The_names_permission_is_case_read()
        {
            Assert.Equal("CustomerRisk.Case.Read", CompanyNamesController.NamesPermission);
        }

        private static ClaimsPrincipal Anonymous() => new(new ClaimsIdentity());
        private static ClaimsPrincipal SignedIn(params string[] permissions) => new(new ClaimsIdentity(
            new[] { new Claim("personId", Guid.NewGuid().ToString()) }.Concat(permissions.Select(p => new Claim("permission", p))), "Bearer"));

        [Theory]
        [MemberData(nameof(Callers))]
        public async Task The_application_authorization_admits_only_a_caller_with_the_names_permission(string _, ClaimsPrincipal caller, bool admitted)
        {
            using var provider = ApplicationServices();
            var controller = typeof(CompanyNamesController);
            var data = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Concat(controller.GetMethod(nameof(CompanyNamesController.NamesByIds))!.GetCustomAttributes<AuthorizeAttribute>(inherit: true));

            var policy = await AuthorizationPolicy.CombineAsync(provider.GetRequiredService<IAuthorizationPolicyProvider>(), data);
            Assert.NotNull(policy);
            var result = await provider.GetRequiredService<IAuthorizationService>().AuthorizeAsync(caller, null, policy!);

            Assert.True(result.Succeeded == admitted, admitted ? "an admitted caller was refused" : "a refused caller was admitted");
        }

        [Fact]
        public async Task Every_refusal_answers_with_its_status_and_a_message_code()
        {
            var s = new Setup();

            async Task Expect(Task<IActionResult> call, int status, string code)
            {
                var result = Assert.IsType<ObjectResult>(await call);
                Assert.Equal(status, result.StatusCode);
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
                Assert.Equal(code, json.RootElement.GetProperty("message").GetString());
            }

            await Expect(s.Controller().NamesByIds(null), 400, CompanyCustomerCodes.InvalidIds);
            await Expect(s.Controller().NamesByIds(new CompanyIdsRequestDto { Ids = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToList() }),
                400, CompanyCustomerCodes.TooManyIds);
            var unbound = s.Controller();
            unbound.ModelState.AddModelError("ids", "not a list of ids");
            await Expect(unbound.NamesByIds(new CompanyIdsRequestDto()), 400, CompanyCustomerCodes.InvalidIds);
        }

        [Fact]
        public void The_json_uses_the_contract_field_names()
        {
            using var provider = ApplicationServices();
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<JsonOptions>>().Value.JsonSerializerOptions;
            string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new CompanyNamesResultDto
            {
                Companies = { new CompanyNamesDto { Names = { new CompanyCustomerNameDto { LanguageId = 10, Name = "n" } } } },
            }, options));
            Assert.Equal(new[] { "companies" }, Keys(json.RootElement));
            Assert.Equal(new[] { "id", "names", "nationalId" }, Keys(json.RootElement.GetProperty("companies")[0]));
            Assert.Equal(new[] { "languageId", "name" }, Keys(json.RootElement.GetProperty("companies")[0].GetProperty("names")[0]));

            var request = JsonSerializer.Deserialize<CompanyIdsRequestDto>("{\"ids\":[\"" + Guid.Empty + "\"]}", options)!;
            Assert.Equal(new[] { Guid.Empty }, request.Ids);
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
