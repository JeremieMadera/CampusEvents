using System.Data.Common;
using CampusEvents.Controllers;
using CampusEvents.Data;
using CampusEvents.Models;
using CampusEvents.Security;
using CampusEvents.Services;
using CampusEvents.ViewModels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace CampusEvents.Tests;

public class Lesson09ConcurrencyTests
{
    private const string OwnerEmail = "owner@example.test";
    private const string ParticipantEmail = "participant@example.test";
    private const string Password = "CampusTestPassword1!";

    private sealed class LockGateInterceptor : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _lockAcquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _triggered;

        public Task LockAcquired => _lockAcquired.Task;

        public void Release() => _releaseGate.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WITH (UPDLOCK, HOLDLOCK)", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                _lockAcquired.TrySetResult();
                await _releaseGate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return result;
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

    private static ApplicationDbContext CreateContext(IsolatedSqlServerDatabase database, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(database.ConnectionString);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }
        return new ApplicationDbContext(builder.Options);
    }

    private static async Task WaitForBlockedLockSessionAsync(string connectionString, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        while (DateTime.UtcNow < deadline)
        {
            await using var cmd = new SqlCommand(@"
                SELECT COUNT(*)
                FROM sys.dm_exec_requests r
                INNER JOIN sys.dm_exec_sessions s ON r.session_id = s.session_id
                WHERE r.database_id = DB_ID()
                  AND r.blocking_session_id <> 0
                  AND r.wait_type LIKE 'LCK_M_%'
                  AND s.is_user_process = 1;", conn);

            var blockedCount = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
            if (blockedCount > 0)
            {
                return;
            }

            await Task.Delay(25, ct);
        }

        throw new TimeoutException("Expected SQL Server lock wait (LCK_M_*) was not observed within 5 seconds.");
    }

    private static ServiceProvider BuildServices(IsolatedSqlServerDatabase database, TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(database.ConnectionString));
        services.AddIdentity<ApplicationUser, IdentityRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>();
        return services.BuildServiceProvider();
    }

    private static async Task<(string ownerId, string participantId, int categoryId)> SeedUsersAndCategoryAsync(
        IsolatedSqlServerDatabase database,
        ServiceProvider services)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        if (await roles.FindByNameAsync(RoleNames.Organizer) is null)
            Assert.True((await roles.CreateAsync(new IdentityRole(RoleNames.Organizer))).Succeeded);
        if (await roles.FindByNameAsync(RoleNames.Administrator) is null)
            Assert.True((await roles.CreateAsync(new IdentityRole(RoleNames.Administrator))).Succeeded);

        var owner = new ApplicationUser { UserName = OwnerEmail, Email = OwnerEmail, DisplayName = "Owner" };
        Assert.True((await users.CreateAsync(owner, Password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(owner, RoleNames.Organizer)).Succeeded);
        Assert.True((await users.AddToRoleAsync(owner, RoleNames.Administrator)).Succeeded);

        var participant = new ApplicationUser { UserName = ParticipantEmail, Email = ParticipantEmail, DisplayName = "Participant" };
        Assert.True((await users.CreateAsync(participant, Password)).Succeeded);

        await using var db = database.CreateContext();
        var cat = new Category { Name = "Academic" };
        db.Categories.Add(cat);
        await db.SaveChangesAsync();

        return (owner.Id, participant.Id, cat.Id);
    }

    private static async Task<int> SeedEventAsync(
        IsolatedSqlServerDatabase database,
        int categoryId,
        string ownerId,
        EventStatus status,
        DateTime start,
        int capacity = 5)
    {
        await using var db = database.CreateContext();
        var ev = new Event
        {
            Title = "Concurrency Event",
            Description = "Coordinated mutation test.",
            CategoryId = categoryId,
            Location = "Hall A",
            StartDateTime = start,
            EndDateTime = start.AddHours(2),
            Capacity = capacity,
            Status = status,
            OrganizerId = ownerId,
            CreatedAt = start.AddDays(-5)
        };
        db.Events.Add(ev);
        await db.SaveChangesAsync();
        return ev.Id;
    }

    private static EventsController BuildEventsController(
        ApplicationDbContext db,
        ServiceProvider sp,
        TimeProvider clock,
        string userId,
        string[] roles)
    {
        var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var controller = new EventsController(NullLogger<EventsController>.Instance, db, clock, userManager);
        var identity = new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId) }
                .Concat(roles.Select(r => new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, r))),
            "TestAuth");
        var httpContext = new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        controller.TempData = new TempDataDictionary(httpContext, new TestTempDataProvider());
        return controller;
    }

    private static AdminController BuildAdminController(
        ApplicationDbContext db,
        TimeProvider clock,
        string adminId)
    {
        var controller = new AdminController(db, clock, NullLogger<AdminController>.Instance);
        var identity = new System.Security.Claims.ClaimsIdentity(
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, adminId),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, RoleNames.Administrator)
            },
            "TestAuth");
        var httpContext = new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        controller.TempData = new TempDataDictionary(httpContext, new TestTempDataProvider());
        return controller;
    }

    private static RegistrationsController BuildRegistrationsController(
        ApplicationDbContext db,
        ServiceProvider sp,
        TimeProvider clock,
        string userId)
    {
        var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var controller = new RegistrationsController(db, userManager, new RegistrationService(db, clock), clock);
        var identity = new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId) },
            "TestAuth");
        var httpContext = new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        controller.TempData = new TempDataDictionary(httpContext, new TestTempDataProvider());
        return controller;
    }

    private sealed class TestTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    [Theory]
    [InlineData(true)]  // Edit locks first -> Publish blocked -> Publish sees past start & refuses
    [InlineData(false)] // Publish locks first -> Edit blocked -> Publish commits Published, then Edit updates Published
    public async Task Interleaving_EditAndPublish_PreserveStartAndStatusInvariants(bool editFirst)
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        await using var sp = BuildServices(database, clock);
        var (ownerId, _, catId) = await SeedUsersAndCategoryAsync(database, sp);
        var now = clock.GetLocalNow().DateTime;
        var eventId = await SeedEventAsync(database, catId, ownerId, EventStatus.Draft, now.AddDays(3));

        var gate = new LockGateInterceptor();
        await using var dbEdit = CreateContext(database, editFirst ? new IInterceptor[] { gate } : []);
        await using var dbPublish = CreateContext(database, editFirst ? [] : new IInterceptor[] { gate });
        using var scopeA = sp.CreateScope();
        using var scopeB = sp.CreateScope();

        var editCtrl = BuildEventsController(dbEdit, sp, clock, ownerId, [RoleNames.Organizer]);
        var publishCtrl = BuildEventsController(dbPublish, sp, clock, ownerId, [RoleNames.Organizer]);

        var pastInput = new EventInputModel
        {
            Title = "Concurrency Event Edited",
            Description = "Edited description.",
            CategoryId = catId,
            Location = "Hall A",
            StartDateTime = editFirst ? now.AddHours(-1) : now.AddDays(5),
            EndDateTime = (editFirst ? now.AddHours(-1) : now.AddDays(5)).AddHours(2),
            Capacity = 5
        };

        Task firstTask = editFirst
            ? editCtrl.Edit(eventId, pastInput)
            : publishCtrl.Publish(eventId);
        await gate.LockAcquired.WaitAsync(TimeSpan.FromSeconds(5));

        Task secondTask = editFirst
            ? publishCtrl.Publish(eventId)
            : editCtrl.Edit(eventId, pastInput);
        try
        {
            await WaitForBlockedLockSessionAsync(database.ConnectionString);
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(firstTask, secondTask);

        await using var verify = database.CreateContext();
        var saved = await verify.Events.AsNoTracking().SingleAsync(e => e.Id == eventId);
        if (editFirst)
        {
            Assert.Equal(EventStatus.Draft, saved.Status);
            Assert.Equal(now.AddHours(-1), saved.StartDateTime);
            Assert.Equal("A Draft Event can be published only before its start date and time.", publishCtrl.TempData["ErrorMessage"]);
        }
        else
        {
            Assert.Equal(EventStatus.Published, saved.Status);
            Assert.Equal("Concurrency Event Edited", saved.Title);
        }
    }

    [Theory]
    [InlineData(true)]  // Edit locks first -> moves start to past -> Organizer Cancel refuses
    [InlineData(false)] // Organizer Cancel locks first -> sets Cancelled -> Edit refuses Cancelled
    public async Task Interleaving_EditAndOrganizerCancel_PreserveLifecycleInvariant(bool editFirst)
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        await using var sp = BuildServices(database, clock);
        var (ownerId, _, catId) = await SeedUsersAndCategoryAsync(database, sp);
        var now = clock.GetLocalNow().DateTime;
        var eventId = await SeedEventAsync(database, catId, ownerId, EventStatus.Published, now.AddDays(3));

        var gate = new LockGateInterceptor();
        await using var dbEdit = CreateContext(database, editFirst ? new IInterceptor[] { gate } : []);
        await using var dbCancel = CreateContext(database, editFirst ? [] : new IInterceptor[] { gate });

        var editCtrl = BuildEventsController(dbEdit, sp, clock, ownerId, [RoleNames.Organizer]);
        var cancelCtrl = BuildEventsController(dbCancel, sp, clock, ownerId, [RoleNames.Organizer]);

        var editInput = new EventInputModel
        {
            Title = "Updated Title",
            Description = "Updated",
            CategoryId = catId,
            Location = "Hall A",
            StartDateTime = now.AddMinutes(-15),
            EndDateTime = now.AddHours(2),
            Capacity = 5
        };

        Task firstTask = editFirst ? editCtrl.Edit(eventId, editInput) : cancelCtrl.Cancel(eventId);
        await gate.LockAcquired.WaitAsync(TimeSpan.FromSeconds(5));
        Task secondTask = editFirst ? cancelCtrl.Cancel(eventId) : editCtrl.Edit(eventId, editInput);
        try
        {
            await WaitForBlockedLockSessionAsync(database.ConnectionString);
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(firstTask, secondTask);

        await using var verify = database.CreateContext();
        var saved = await verify.Events.AsNoTracking().SingleAsync(e => e.Id == eventId);
        Assert.Equal(ownerId, saved.OrganizerId);
        if (editFirst)
        {
            Assert.Equal(EventStatus.Published, saved.Status);
            Assert.Equal("A Published Event can be cancelled only before it starts.", cancelCtrl.TempData["ErrorMessage"]);
        }
        else
        {
            Assert.Equal(EventStatus.Cancelled, saved.Status);
            Assert.Equal("A Cancelled Event can no longer be edited.", editCtrl.TempData["ErrorMessage"]);
        }
    }

    [Theory]
    [InlineData(true)]  // Edit locks first -> moves start to past -> Admin CancelEvent refuses
    [InlineData(false)] // Admin CancelEvent locks first -> sets Cancelled -> Edit refuses Cancelled
    public async Task Interleaving_EditAndAdminCancel_PreserveOwnerAndLifecycleInvariant(bool editFirst)
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        await using var sp = BuildServices(database, clock);
        var (ownerId, _, catId) = await SeedUsersAndCategoryAsync(database, sp);
        var now = clock.GetLocalNow().DateTime;
        var eventId = await SeedEventAsync(database, catId, ownerId, EventStatus.Published, now.AddDays(3));

        var gate = new LockGateInterceptor();
        await using var dbEdit = CreateContext(database, editFirst ? new IInterceptor[] { gate } : []);
        await using var dbAdmin = CreateContext(database, editFirst ? [] : new IInterceptor[] { gate });

        var editCtrl = BuildEventsController(dbEdit, sp, clock, ownerId, [RoleNames.Organizer]);
        var adminCtrl = BuildAdminController(dbAdmin, clock, ownerId);

        var editInput = new EventInputModel
        {
            Title = "Admin Interleave Edit",
            Description = "Updated",
            CategoryId = catId,
            Location = "Hall A",
            StartDateTime = now.AddMinutes(-5),
            EndDateTime = now.AddHours(1),
            Capacity = 5
        };

        Task firstTask = editFirst ? editCtrl.Edit(eventId, editInput) : adminCtrl.CancelEvent(eventId, 2, 25);
        await gate.LockAcquired.WaitAsync(TimeSpan.FromSeconds(5));
        Task secondTask = editFirst ? adminCtrl.CancelEvent(eventId, 2, 25) : editCtrl.Edit(eventId, editInput);
        try
        {
            await WaitForBlockedLockSessionAsync(database.ConnectionString);
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(firstTask, secondTask);

        await using var verify = database.CreateContext();
        var saved = await verify.Events.AsNoTracking().SingleAsync(e => e.Id == eventId);
        Assert.Equal(ownerId, saved.OrganizerId);
        if (editFirst)
        {
            Assert.Equal(EventStatus.Published, saved.Status);
            Assert.Equal("A Published Event can be cancelled only before it starts.", adminCtrl.TempData["ErrorMessage"]);
        }
        else
        {
            Assert.Equal(EventStatus.Cancelled, saved.Status);
            Assert.Equal("A Cancelled Event can no longer be edited.", editCtrl.TempData["ErrorMessage"]);
        }
    }

    [Theory]
    [InlineData(true)]  // Edit locks first -> moves start to past -> Registration Cancel refuses & row stays
    [InlineData(false)] // Registration Cancel locks first -> removes row -> Edit lowers Capacity to 0 cleanly
    public async Task Interleaving_EditAndParticipantRegistrationCancel_PreserveTimeAndCountInvariants(bool editFirst)
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        await using var sp = BuildServices(database, clock);
        var (ownerId, participantId, catId) = await SeedUsersAndCategoryAsync(database, sp);
        var now = clock.GetLocalNow().DateTime;
        var eventId = await SeedEventAsync(database, catId, ownerId, EventStatus.Published, now.AddDays(3), capacity: 1);

        int regId;
        await using (var arrange = database.CreateContext())
        {
            var reg = new Registration { UserId = participantId, EventId = eventId, CreatedAt = now };
            arrange.Registrations.Add(reg);
            await arrange.SaveChangesAsync();
            regId = reg.Id;
        }

        var gate = new LockGateInterceptor();
        await using var dbEdit = CreateContext(database, editFirst ? new IInterceptor[] { gate } : []);
        await using var dbReg = CreateContext(database, editFirst ? [] : new IInterceptor[] { gate });

        var editCtrl = BuildEventsController(dbEdit, sp, clock, ownerId, [RoleNames.Organizer]);
        var regCtrl = BuildRegistrationsController(dbReg, sp, clock, participantId);

        var editInput = new EventInputModel
        {
            Title = "Capacity/Time Edit",
            Description = "Updated",
            CategoryId = catId,
            Location = "Hall A",
            StartDateTime = editFirst ? now.AddMinutes(-10) : now.AddDays(4),
            EndDateTime = (editFirst ? now.AddMinutes(-10) : now.AddDays(4)).AddHours(2),
            Capacity = 1
        };

        Task firstTask = editFirst ? editCtrl.Edit(eventId, editInput) : regCtrl.Cancel(regId);
        await gate.LockAcquired.WaitAsync(TimeSpan.FromSeconds(5));
        Task secondTask = editFirst ? regCtrl.Cancel(regId) : editCtrl.Edit(eventId, editInput);
        try
        {
            await WaitForBlockedLockSessionAsync(database.ConnectionString);
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(firstTask, secondTask);

        await using var verify = database.CreateContext();
        var exists = await verify.Registrations.AnyAsync(r => r.Id == regId);
        if (editFirst)
        {
            Assert.True(exists);
            Assert.Equal("A Registration can be cancelled only before the Event begins.", regCtrl.TempData["ErrorMessage"]);
        }
        else
        {
            Assert.False(exists);
        }
    }

    [Theory]
    [InlineData(true)]  // Register locks first -> persists 1 seat -> Admin CancelEvent marks Cancelled
    [InlineData(false)] // Admin CancelEvent locks first -> sets Cancelled -> Register refuses Unavailable (0 rows)
    public async Task Interleaving_RegisterAndAdminCancel_PreserveStatusAndSeatInvariants(bool registerFirst)
    {
        await using var database = await IsolatedSqlServerDatabase.CreateAsync();
        var clock = FixedClock();
        await using var sp = BuildServices(database, clock);
        var (ownerId, participantId, catId) = await SeedUsersAndCategoryAsync(database, sp);
        var now = clock.GetLocalNow().DateTime;
        var eventId = await SeedEventAsync(database, catId, ownerId, EventStatus.Published, now.AddDays(3), capacity: 1);

        var gate = new LockGateInterceptor();
        await using var dbReg = CreateContext(database, registerFirst ? new IInterceptor[] { gate } : []);
        await using var dbAdmin = CreateContext(database, registerFirst ? [] : new IInterceptor[] { gate });

        var regService = new RegistrationService(dbReg, clock);
        var adminCtrl = BuildAdminController(dbAdmin, clock, ownerId);

        Task<RegistrationAttemptStatus>? regTask = null;
        Task? adminTask = null;

        if (registerFirst)
        {
            regTask = regService.TryRegisterAsync(participantId, eventId);
            await gate.LockAcquired.WaitAsync(TimeSpan.FromSeconds(5));
            adminTask = adminCtrl.CancelEvent(eventId, 1, 10);
        }
        else
        {
            adminTask = adminCtrl.CancelEvent(eventId, 1, 10);
            await gate.LockAcquired.WaitAsync(TimeSpan.FromSeconds(5));
            regTask = regService.TryRegisterAsync(participantId, eventId);
        }

        try
        {
            await WaitForBlockedLockSessionAsync(database.ConnectionString);
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(regTask, adminTask);

        await using var verify = database.CreateContext();
        var saved = await verify.Events.AsNoTracking().SingleAsync(e => e.Id == eventId);
        var regCount = await verify.Registrations.CountAsync(r => r.EventId == eventId);
        Assert.Equal(EventStatus.Cancelled, saved.Status);

        if (registerFirst)
        {
            Assert.Equal(RegistrationAttemptStatus.Success, await regTask);
            Assert.Equal(1, regCount);
        }
        else
        {
            Assert.Equal(RegistrationAttemptStatus.Unavailable, await regTask);
            Assert.Equal(0, regCount);
        }
    }
}

