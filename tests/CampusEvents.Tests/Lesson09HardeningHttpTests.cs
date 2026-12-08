using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using CampusEvents.Data;
using CampusEvents.Models;
using CampusEvents.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CampusEvents.Tests;

public class Lesson09HardeningHttpTests
{
    private const string OwnerEmail = "owner@example.test";
    private const string OtherEmail = "other@example.test";
    private const string ParticipantEmail = "participant@example.test";
    private const string Password = "CampusTestPassword1!";

    private sealed class CapturedLogEntry
    {
        public string Category { get; init; } = string.Empty;
        public LogLevel Level { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    private sealed class InMemoryLogCollector : ILoggerProvider
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CollectorLogger(categoryName, Entries);

        public void Dispose() { }

        private sealed class CollectorLogger(string categoryName, ConcurrentQueue<CapturedLogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(new CapturedLogEntry
                {
                    Category = categoryName,
                    Level = logLevel,
                    Message = formatter(state, exception)
                });
            }
        }
    }

    private sealed class TestFaultStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                next(app);
                app.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Path.Equals("/__test-fault", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Simulated SQL secret leak Server=prod-sql Password=SuperSecret");
                    }

                    await nextMiddleware();
                });
            };
        }
    }

    private static FakeTimeProvider FixedClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 15, 16, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone(
            "CemsFixedUtcMinus4",
            TimeSpan.FromHours(-4),
            "CEMS fixed UTC-04 test zone",
            "CEMS fixed UTC-04 test zone"));
        return clock;
    }

    private static WebApplicationFactory<Program> CreateHost(
        IsolatedSqlServerDatabase database,
        TimeProvider clock,
        string environment = "Testing",
        Dictionary<string, string?>? extraConfig = null,
        InMemoryLogCollector? logCollector = null,
        bool enableTestFaultRoute = false)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString);

            string solutionRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            builder.UseContentRoot(Path.Combine(solutionRoot, "src", "CampusEvents"));

            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = database.ConnectionString
            };
            if (extraConfig is not null)
            {
                foreach (var pair in extraConfig)
                {
                    settings[pair.Key] = pair.Value;
                }
            }

            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            if (logCollector is not null)
            {
                builder.ConfigureLogging(logging =>
                {
                    logging.AddFilter("Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware", LogLevel.Information);
                    logging.AddProvider(logCollector);
                });
            }

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                services.RemoveAll<ApplicationDbContext>();
                services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(database.ConnectionString));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);

                if (enableTestFaultRoute)
                {
                    services.AddTransient<IStartupFilter, TestFaultStartupFilter>();
                }
            });
        });
    }

    private static HttpClient Browser(WebApplicationFactory<Program> host)
    {
        return host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
            BaseAddress = new Uri("https://localhost")
        });
    }

    private static async Task<string> FormTokenAsync(HttpClient browser, string path)
    {
        var response = await browser.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, "Expected the server-rendered antiforgery token.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task<(string ownerId, string otherId, string participantId)> SeedAccountsAsync(
        WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        if (await roles.FindByNameAsync(RoleNames.Organizer) is null)
        {
            Assert.True((await roles.CreateAsync(new IdentityRole(RoleNames.Organizer))).Succeeded);
        }

        if (await roles.FindByNameAsync(RoleNames.Administrator) is null)
        {
            Assert.True((await roles.CreateAsync(new IdentityRole(RoleNames.Administrator))).Succeeded);
        }

        async Task<string> CreateAsync(string email, params string[] assignedRoles)
        {
            var user = new ApplicationUser { UserName = email, Email = email, DisplayName = email };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            foreach (var role in assignedRoles)
            {
                Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            }
            return user.Id;
        }

        var ownerId = await CreateAsync(OwnerEmail, RoleNames.Organizer);
        var otherId = await CreateAsync(OtherEmail, RoleNames.Organizer);
        var participantId = await CreateAsync(ParticipantEmail);
        return (ownerId, otherId, participantId);
    }

    [Fact]
    public async Task ErrorHandler_NonDevelopmentFaultReturns500WithoutSecrets()
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        using var host = CreateHost(database, FixedClock(), environment: "Production", enableTestFaultRoute: true);
        using var client = Browser(host);

        var faultResponse = await client.GetAsync("/__test-fault");
        Assert.Equal(HttpStatusCode.InternalServerError, faultResponse.StatusCode);
        var faultHtml = await faultResponse.Content.ReadAsStringAsync();
        Assert.Contains("Something went wrong", faultHtml);
        Assert.Contains("We could not complete your request. Please try again later.", faultHtml);
        Assert.Contains("Return to Events", faultHtml);
        Assert.DoesNotContain("Simulated SQL secret leak", faultHtml);
        Assert.DoesNotContain("SuperSecret", faultHtml);
        Assert.DoesNotContain("prod-sql", faultHtml);

        var directErrorResponse = await client.GetAsync("/Home/Error");
        Assert.Equal(HttpStatusCode.InternalServerError, directErrorResponse.StatusCode);
        var directHtml = await directErrorResponse.Content.ReadAsStringAsync();
        Assert.Contains("Something went wrong", directHtml);
    }

    [Fact]
    public async Task AccountRateLimit_LoginAndRegisterEnforce429AndReplenish()
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        var rateConfig = new Dictionary<string, string?>
        {
            ["RateLimiting:AccountPost:PermitLimit"] = "2",
            ["RateLimiting:AccountPost:WindowSeconds"] = "2"
        };
        using var host = CreateHost(database, clock, extraConfig: rateConfig);
        var (_, otherId, _) = await SeedAccountsAsync(host);

        int categoryId;
        int eventId;
        await using (var arrange = database.CreateContext())
        {
            var category = new Category { Name = "Academic" };
            arrange.Categories.Add(category);
            await arrange.SaveChangesAsync();
            categoryId = category.Id;

            var ev = new Event
            {
                Title = "Rate Check Event",
                Description = "Event unaffected by account limiter.",
                CategoryId = categoryId,
                Location = "Main Hall",
                StartDateTime = clock.GetLocalNow().DateTime.AddDays(2),
                EndDateTime = clock.GetLocalNow().DateTime.AddDays(2).AddHours(2),
                Capacity = 10,
                Status = EventStatus.Published,
                OrganizerId = otherId,
                CreatedAt = clock.GetLocalNow().DateTime
            };
            arrange.Events.Add(ev);
            await arrange.SaveChangesAsync();
            eventId = ev.Id;
        }

        using var browser = Browser(host);
        var loginToken = await FormTokenAsync(browser, "/Account/Login");
        var badLoginForm = new Dictionary<string, string>
        {
            ["Email"] = ParticipantEmail,
            ["Password"] = "WrongPassword1!",
            ["ReturnUrl"] = "/Events",
            ["__RequestVerificationToken"] = loginToken
        };

        // 2 allowed POSTs back-to-back, 3rd returns HTTP 429
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(badLoginForm))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(badLoginForm))).StatusCode);

        var login3 = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(badLoginForm));
        Assert.Equal(HttpStatusCode.TooManyRequests, login3.StatusCode);
        Assert.True(login3.Headers.Contains("Retry-After"));
        Assert.Contains("Too many attempts. Please try again later.", await login3.Content.ReadAsStringAsync());

        // Separate route budget on /Account/Register: 2 allowed, 3rd returns 429 and persists NO user
        using var anon = Browser(host);
        var registerToken = await FormTokenAsync(anon, "/Account/Register");
        async Task<HttpResponseMessage> PostRegisterAsync(string email) =>
            await anon.PostAsync("/Account/Register", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["DisplayName"] = email,
                ["Email"] = email,
                ["Password"] = Password,
                ["ConfirmPassword"] = Password,
                ["__RequestVerificationToken"] = registerToken
            }));

        Assert.Equal(HttpStatusCode.Redirect, (await PostRegisterAsync("user1@example.test")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostRegisterAsync("user2@example.test")).StatusCode);
        var registerThrottled = await PostRegisterAsync("throttled@example.test");
        Assert.Equal(HttpStatusCode.TooManyRequests, registerThrottled.StatusCode);
        Assert.Contains("Too many attempts. Please try again later.", await registerThrottled.Content.ReadAsStringAsync());

        await using (var verify = database.CreateContext())
        {
            Assert.False(await verify.Users.AnyAsync(user => user.Email == "throttled@example.test"));
        }

        // Wait for 2s window replenishment -> sign in succeeds, and RegistrationsController.Register is unaffected
        await Task.Delay(2200);
        var validLoginForm = new Dictionary<string, string>
        {
            ["Email"] = ParticipantEmail,
            ["Password"] = Password,
            ["ReturnUrl"] = "/Events",
            ["__RequestVerificationToken"] = loginToken
        };
        var loginRecovered = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(validLoginForm));
        Assert.Equal(HttpStatusCode.Redirect, loginRecovered.StatusCode);

        var detailsToken = await FormTokenAsync(browser, $"/Events/Details/{eventId}");
        var reg1 = await browser.PostAsync($"/Registrations/Register/{eventId}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = detailsToken
        }));
        Assert.Equal(HttpStatusCode.Redirect, reg1.StatusCode);
    }

    [Fact]
    public async Task HttpLogging_CapturesMetadataOnlyAndExcludesSensitiveData()
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var collector = new InMemoryLogCollector();
        var rateConfig = new Dictionary<string, string?>
        {
            ["RateLimiting:AccountPost:PermitLimit"] = "1",
            ["RateLimiting:AccountPost:WindowSeconds"] = "60",
            ["Logging:LogLevel:Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware"] = "Information"
        };
        using var host = CreateHost(
            database,
            FixedClock(),
            environment: "Production",
            extraConfig: rateConfig,
            logCollector: collector,
            enableTestFaultRoute: true);
        await SeedAccountsAsync(host);

        using var browser = Browser(host);

        // 1. Normal public GET with a query secret that must NOT appear in logs
        var getEvents = await browser.GetAsync("/Events?search=QuerySecretValue123");
        Assert.Equal(HttpStatusCode.OK, getEvents.StatusCode);

        // 2. Exhaust account POST limiter -> HTTP 429 with valid token and sensitive password
        var loginToken = await FormTokenAsync(browser, "/Account/Login");
        var form = new Dictionary<string, string>
        {
            ["Email"] = ParticipantEmail,
            ["Password"] = "SuperSecretPassword99!",
            ["ReturnUrl"] = "/Events",
            ["__RequestVerificationToken"] = loginToken
        };
        var okLogin = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, okLogin.StatusCode);

        var throttledLogin = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.TooManyRequests, throttledLogin.StatusCode);

        // 3. Handled unexpected fault -> HTTP 500
        var faultResponse = await browser.GetAsync("/__test-fault");
        Assert.Equal(HttpStatusCode.InternalServerError, faultResponse.StatusCode);

        var httpLogs = collector.Entries
            .Where(entry => entry.Category == "Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware")
            .Select(entry => entry.Message)
            .ToList();

        Assert.NotEmpty(httpLogs);
        Assert.Contains(httpLogs, msg => msg.Contains("/Events") && msg.Contains("200") && msg.Contains("Duration"));
        Assert.Contains(httpLogs, msg => msg.Contains("/Account/Login") && msg.Contains("429"));
        Assert.Contains(httpLogs, msg => msg.Contains("/__test-fault") && msg.Contains("500"));

        var combinedHttpLogs = string.Join("\n", httpLogs);
        Assert.DoesNotContain("QuerySecretValue123", combinedHttpLogs);
        Assert.DoesNotContain("SuperSecretPassword99!", combinedHttpLogs);
        Assert.DoesNotContain(".AspNetCore.Identity", combinedHttpLogs);
        Assert.DoesNotContain("__RequestVerificationToken", combinedHttpLogs);
        Assert.DoesNotContain("Simulated SQL secret leak", combinedHttpLogs);
    }

    [Fact]
    public async Task SecurityEvents_LogBoundedMetadataWithoutCredentialsOrRoster()
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        var collector = new InMemoryLogCollector();
        using var host = CreateHost(database, clock, logCollector: collector);
        var (ownerId, otherId, participantId) = await SeedAccountsAsync(host);

        int foreignEventId;
        await using (var arrange = database.CreateContext())
        {
            var category = new Category { Name = "Academic" };
            arrange.Categories.Add(category);
            await arrange.SaveChangesAsync();

            var ev = new Event
            {
                Title = "Restricted Roster Event",
                Description = "Contains participant roster.",
                CategoryId = category.Id,
                Location = "Lab 2",
                StartDateTime = clock.GetLocalNow().DateTime.AddDays(3),
                EndDateTime = clock.GetLocalNow().DateTime.AddDays(3).AddHours(1),
                Capacity = 5,
                Status = EventStatus.Published,
                OrganizerId = otherId,
                CreatedAt = clock.GetLocalNow().DateTime
            };
            arrange.Events.Add(ev);
            await arrange.SaveChangesAsync();
            foreignEventId = ev.Id;

            var rosterUser = new ApplicationUser
            {
                UserName = "roster.secret@example.test",
                Email = "roster.secret@example.test",
                DisplayName = "Roster Secret DisplayName"
            };
            arrange.Users.Add(rosterUser);
            await arrange.SaveChangesAsync();

            arrange.Registrations.Add(new Registration
            {
                UserId = rosterUser.Id,
                EventId = foreignEventId,
                CreatedAt = clock.GetLocalNow().DateTime
            });
            await arrange.SaveChangesAsync();
        }

        // Ordinary Organizer attempts foreign roster -> denied, bounded security log only
        using var ownerBrowser = Browser(host);
        var ownerToken = await FormTokenAsync(ownerBrowser, "/Account/Login");
        await ownerBrowser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = OwnerEmail,
            ["Password"] = Password,
            ["ReturnUrl"] = "/Events",
            ["__RequestVerificationToken"] = ownerToken
        }));

        var deniedRoster = await ownerBrowser.GetAsync($"/Events/Registrations/{foreignEventId}");
        Assert.Equal(HttpStatusCode.NotFound, deniedRoster.StatusCode);

        // Grant Administrator to owner account and verify bounded security events
        using (var scope = host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var ownerUser = await users.FindByIdAsync(ownerId);
            Assert.True((await users.AddToRoleAsync(ownerUser!, RoleNames.Administrator)).Succeeded);
        }

        using var adminBrowser = Browser(host);
        var adminLoginToken = await FormTokenAsync(adminBrowser, "/Account/Login");
        await adminBrowser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = OwnerEmail,
            ["Password"] = Password,
            ["ReturnUrl"] = "/Admin",
            ["__RequestVerificationToken"] = adminLoginToken
        }));

        var adminUsersToken = await FormTokenAsync(adminBrowser, "/AdminUsers");
        var grantResp = await adminBrowser.PostAsync($"/AdminUsers/GrantOrganizer/{participantId}",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = adminUsersToken
            }));
        Assert.Equal(HttpStatusCode.Redirect, grantResp.StatusCode);

        var adminEventsToken = await FormTokenAsync(adminBrowser, "/Admin/Events");
        var cancelResp = await adminBrowser.PostAsync($"/Admin/CancelEvent/{foreignEventId}",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = adminEventsToken
            }));
        Assert.Equal(HttpStatusCode.Redirect, cancelResp.StatusCode);

        var securityLogs = collector.Entries
            .Where(entry => entry.Message.Contains("Security action"))
            .Select(entry => entry.Message)
            .ToList();

        Assert.Contains(securityLogs, m => m.Contains("OrganizerRosterAccess") && m.Contains(ownerId) && m.Contains("DeniedOrNotFound"));
        Assert.Contains(securityLogs, m => m.Contains("OrganizerGrant") && m.Contains(ownerId) && m.Contains(participantId) && m.Contains("Succeeded"));
        Assert.Contains(securityLogs, m => m.Contains("AdminCancelEvent") && m.Contains(ownerId) && m.Contains($"Event/{foreignEventId}") && m.Contains("Succeeded"));

        var allMessages = string.Join("\n", collector.Entries.Select(e => e.Message));
        Assert.DoesNotContain("roster.secret@example.test", allMessages);
        Assert.DoesNotContain("Roster Secret DisplayName", allMessages);
        Assert.DoesNotContain(Password, allMessages);
        Assert.DoesNotContain("Trusted_Connection", allMessages);
    }
}

