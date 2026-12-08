using CampusEvents.Data;
using CampusEvents.Models;
using CampusEvents.Security;
using CampusEvents.Services;
using CampusEvents.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace CampusEvents.Controllers;

public class EventsController : Controller
{
    private readonly ILogger<EventsController> _logger;
    private readonly ApplicationDbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly UserManager<ApplicationUser> _userManager;
    private const int DefaultPageSize = 10;
    private static readonly int[] AllowedPageSizes = { 10, 25, 50 };

    public EventsController(
        ILogger<EventsController> logger,
        ApplicationDbContext context,
        TimeProvider timeProvider,
        UserManager<ApplicationUser> userManager)
    {
        _logger = logger;
        _context = context;
        _timeProvider = timeProvider;
        _userManager = userManager;
    }

    private ViewResult EventNotFound()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        return View("EventNotFound");
    }

    // The public catalog must remain accessible to anonymous visitors.
    public async Task<IActionResult> Index(string? search, int? categoryId, int? page, int? pageSize)
    {
        _logger.LogInformation("Loading Published upcoming CEMS events with public filters and paging.");

        var pageSizeWasSupplied = Request.Query.ContainsKey(nameof(pageSize));
        if (pageSizeWasSupplied && (!pageSize.HasValue || !AllowedPageSizes.Contains(pageSize.Value)))
        {
            var errorViewModel = new ErrorPageViewModel
            {
                Title = "Invalid Page Size",
                Message = "Choose a page size of 10, 25, or 50.",
                ReturnUrl = Url.Action("Index", "Events"),
                ReturnLabel = "Return to Events"
            };
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return View("BadRequest", errorViewModel);
        }

        var currentPageSize = pageSize.GetValueOrDefault(DefaultPageSize);
        var now = _timeProvider.GetLocalNow().DateTime;

        IQueryable<Event> query = _context.Events
            .AsNoTracking()
            .Include(item => item.Category)
            .Where(item => item.Status == EventStatus.Published && item.StartDateTime > now);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(item => item.Title.Contains(term) || item.Location.Contains(term));
        }
        if (categoryId.HasValue)
        {
            query = query.Where(item => item.CategoryId == categoryId.Value);
        }

        var totalCount = await query.CountAsync();
        var totalPages = (int)Math.Ceiling(totalCount / (double)currentPageSize);
        var currentPage = page.GetValueOrDefault(1);
        if (currentPage < 1) currentPage = 1;
        if (totalPages > 0 && currentPage > totalPages) currentPage = totalPages;
        if (totalPages == 0) currentPage = 1;

        var offset = ((long)currentPage - 1) * currentPageSize;
        if (offset > int.MaxValue)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return View("BadRequest", new ErrorPageViewModel
            {
                Title = "Page Range Unavailable",
                Message = "Choose an earlier page in the event catalog.",
                ReturnUrl = Url.Action("Index", "Events"),
                ReturnLabel = "Return to Events"
            });
        }

        var events = await query
            .OrderBy(item => item.StartDateTime)
            .ThenBy(item => item.Id)
            .Skip((int)offset)
            .Take(currentPageSize)
            .ToListAsync();

        var categories = await _context.Categories
            .AsNoTracking()
            .OrderBy(category => category.Name)
            .ToListAsync();

        return View(new EventSearchViewModel
        {
            Events = events,
            Categories = categories,
            Search = search,
            CategoryId = categoryId,
            CurrentPage = currentPage,
            PageSize = currentPageSize,
            PageSizeOptions = AllowedPageSizes,
            TotalCount = totalCount,
            TotalPages = totalPages
        });
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id)
    {
        var eventItem = await _context.Events
            .AsNoTracking()
            .Include(eventItem => eventItem.Category)
            .Include(eventItem => eventItem.Organizer)
            .FirstOrDefaultAsync(eventItem => eventItem.Id == id &&
                (eventItem.Status == EventStatus.Published || eventItem.Status == EventStatus.Cancelled));

        if (eventItem is null) return EventNotFound();

        var currentRegistrationCount = await _context.Registrations.CountAsync(registration =>
            registration.EventId == eventItem.Id);

        var isCurrentUserRegistered = false;

        if (User.Identity?.IsAuthenticated == true)
        {
            var currentUser = await _userManager.GetUserAsync(User);

            if (currentUser is not null)
            {
                isCurrentUserRegistered = await _context.Registrations.AnyAsync(registration =>
                    registration.EventId == eventItem.Id && registration.UserId == currentUser.Id);
            }
        }

        var model = new EventDetailsViewModel
        {
            EventItem = eventItem,
            CurrentRegistrationCount = currentRegistrationCount,
            RemainingCapacity = Math.Max(0, eventItem.Capacity - currentRegistrationCount),
            IsCurrentUserRegistered = isCurrentUserRegistered
        };

        return View(model);
    }

    [HttpGet]
    [Authorize(Roles = RoleNames.Organizer)]
    public async Task<IActionResult> Manage()
    {
        var organizer = await _userManager.GetUserAsync(User);
        if (organizer is null) return Challenge();

        var events = await _context.Events
            .AsNoTracking()
            .Include(item => item.Category)
            .Where(item => item.OrganizerId == organizer.Id)
            .OrderBy(item => item.StartDateTime)
            .ThenBy(item => item.Id)
            .ToListAsync();

        return View(events);
    }

    private async Task PopulateCategoryOptionsAsync(EventInputModel model)
    {
        var categories = await _context.Categories
            .AsNoTracking()
            .OrderBy(category => category.Name)
            .ToListAsync();

        model.CategoryOptions = categories
            .Select(category => new SelectListItem(category.Name, category.Id.ToString()))
            .ToList();
    }

    private async Task ValidateCategoryAsync(EventInputModel model)
    {
        if (!model.CategoryId.HasValue || model.CategoryId.Value <= 0) return;

        var exists = await _context.Categories
            .AnyAsync(category => category.Id == model.CategoryId.Value);

        if (!exists)
        {
            ModelState.AddModelError(nameof(model.CategoryId), "Select an existing Category.");
        }
    }

    [HttpGet]
    [Authorize(Roles = RoleNames.Organizer)]
    public async Task<IActionResult> Create()
    {
        var model = new EventInputModel();
        await PopulateCategoryOptionsAsync(model);
        return View(model);
    }

    [HttpPost]
    [Authorize(Roles = RoleNames.Organizer)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(EventInputModel model)
    {
        await ValidateCategoryAsync(model);
        if (!ModelState.IsValid)
        {
            await PopulateCategoryOptionsAsync(model);
            return View(model);
        }

        var organizer = await _userManager.GetUserAsync(User);
        if (organizer is null) return Challenge();

        var now = _timeProvider.GetLocalNow().DateTime;
        var item = new Event
        {
            Title = model.Title.Trim(),
            Description = model.Description.Trim(),
            CategoryId = model.CategoryId!.Value,
            Location = model.Location.Trim(),
            StartDateTime = model.StartDateTime!.Value,
            EndDateTime = model.EndDateTime!.Value,
            Capacity = model.Capacity!.Value,
            OrganizerId = organizer.Id,
            Status = EventStatus.Draft,
            CreatedAt = now
        };

        _context.Events.Add(item);
        await _context.SaveChangesAsync();
        return RedirectToAction(nameof(Manage));
    }

    [HttpGet]
    [Authorize(Roles = RoleNames.Organizer)]
    public async Task<IActionResult> Edit(int id)
    {
        var organizer = await _userManager.GetUserAsync(User);
        if (organizer is null) return Challenge();

        var eventItem = await _context.Events
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id && item.OrganizerId == organizer.Id);

        if (eventItem is null) return EventNotFound();

        if (eventItem.Status == EventStatus.Cancelled)
        {
            TempData["ErrorMessage"] = "A Cancelled Event can no longer be edited.";
            return RedirectToAction(nameof(Manage));
        }

        if (eventItem.Status != EventStatus.Draft && eventItem.Status != EventStatus.Published) return EventNotFound();

        var model = new EventInputModel
        {
            Title = eventItem.Title,
            Description = eventItem.Description,
            CategoryId = eventItem.CategoryId,
            Location = eventItem.Location,
            StartDateTime = eventItem.StartDateTime,
            EndDateTime = eventItem.EndDateTime,
            Capacity = eventItem.Capacity
        };

        await PopulateCategoryOptionsAsync(model);
        return View(model);
    }

    private async Task<Event?> LoadOwnedEventForUpdateAsync(int id, string organizerId)
    {
        var eventItem = await EventWriteLock.LoadAsync(_context, id);
        return eventItem?.OrganizerId == organizerId ? eventItem : null;
    }

    [HttpPost]
    [Authorize(Roles = RoleNames.Organizer)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, EventInputModel model)
    {
        var organizer = await _userManager.GetUserAsync(User);

        if (organizer is null)
        {
            return Challenge();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();

        var eventItem = await LoadOwnedEventForUpdateAsync(id, organizer.Id);

        if (eventItem is null)
        {
            await transaction.RollbackAsync();
            return EventNotFound();
        }

        if (eventItem.Status == EventStatus.Cancelled)
        {
            await transaction.RollbackAsync();

            TempData["ErrorMessage"] = "A Cancelled Event can no longer be edited.";

            return RedirectToAction(nameof(Manage));
        }

        if (eventItem.Status != EventStatus.Draft && eventItem.Status != EventStatus.Published)
        {
            await transaction.RollbackAsync();
            return EventNotFound();
        }

        await ValidateCategoryAsync(model);

        if (eventItem.Status == EventStatus.Published && model.Capacity is int proposedCapacity)
        {
            var currentRegistrationCount = await _context.Registrations.CountAsync(registration =>
                registration.EventId == eventItem.Id);

            if (proposedCapacity < currentRegistrationCount)
            {
                ModelState.AddModelError(nameof(EventInputModel.Capacity),
                    $"Capacity cannot be lower than the current registration count ({currentRegistrationCount}).");
            }
        }

        if (!ModelState.IsValid)
        {
            await transaction.RollbackAsync();

            await PopulateCategoryOptionsAsync(model);

            return View(model);
        }

        eventItem.Title = model.Title.Trim();
        eventItem.Description = model.Description.Trim();
        eventItem.CategoryId = model.CategoryId!.Value;
        eventItem.Location = model.Location.Trim();
        eventItem.StartDateTime = model.StartDateTime!.Value;
        eventItem.EndDateTime = model.EndDateTime!.Value;
        eventItem.Capacity = model.Capacity!.Value;

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        TempData["StatusMessage"] = $"{eventItem.Title} was updated.";

        return RedirectToAction(nameof(Manage));
    }

    [HttpPost]
    [Authorize(Roles = RoleNames.Organizer)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Publish(int id)
    {
        var organizer = await _userManager.GetUserAsync(User);
        if (organizer is null) return Challenge();

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var eventItem = await EventWriteLock.LoadAsync(_context, id);
        if (eventItem is null || eventItem.OrganizerId != organizer.Id)
        {
            await transaction.RollbackAsync();
            return EventNotFound();
        }

        if (eventItem.Status != EventStatus.Draft)
        {
            await transaction.RollbackAsync();
            TempData["ErrorMessage"] = "Only a Draft Event can be published.";
            return RedirectToAction(nameof(Manage));
        }

        var now = _timeProvider.GetLocalNow().DateTime;
        if (eventItem.StartDateTime <= now)
        {
            await transaction.RollbackAsync();
            TempData["ErrorMessage"] = "A Draft Event can be published only before its start date and time.";
            return RedirectToAction(nameof(Manage));
        }

        eventItem.Status = EventStatus.Published;
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        TempData["StatusMessage"] = $"{eventItem.Title} was published.";
        return RedirectToAction(nameof(Manage));
    }

    [HttpPost]
    [Authorize(Roles = RoleNames.Organizer)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id)
    {
        var organizer = await _userManager.GetUserAsync(User);
        if (organizer is null) return Challenge();

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var eventItem = await EventWriteLock.LoadAsync(_context, id);
        if (eventItem is null || eventItem.OrganizerId != organizer.Id)
        {
            await transaction.RollbackAsync();
            return EventNotFound();
        }

        if (eventItem.Status != EventStatus.Published)
        {
            await transaction.RollbackAsync();
            TempData["ErrorMessage"] = "Only a Published Event can be cancelled.";
            return RedirectToAction(nameof(Manage));
        }

        var now = _timeProvider.GetLocalNow().DateTime;
        if (eventItem.StartDateTime <= now)
        {
            await transaction.RollbackAsync();
            TempData["ErrorMessage"] = "A Published Event can be cancelled only before it starts.";
            return RedirectToAction(nameof(Manage));
        }

        eventItem.Status = EventStatus.Cancelled;
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        TempData["StatusMessage"] = $"{eventItem.Title} was cancelled.";
        return RedirectToAction(nameof(Manage));
    }

    [HttpGet]
    [Authorize(Roles = RoleNames.Organizer)]
    public async Task<IActionResult> Delete(int id)
    {
        var organizer = await _userManager.GetUserAsync(User);
        if (organizer is null) return Challenge();

        var eventItem = await _context.Events
            .AsNoTracking()
            .Include(item => item.Category)
            .FirstOrDefaultAsync(item => item.Id == id && item.OrganizerId == organizer.Id && item.Status == EventStatus.Draft);

        if (eventItem is null) return EventNotFound();

        return View(eventItem);
    }

    [HttpPost]
    [Authorize(Roles = RoleNames.Organizer)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        var organizer = await _userManager.GetUserAsync(User);

        if (organizer is null)
        {
            return Challenge();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();

        var eventItem = await LoadOwnedEventForUpdateAsync(id, organizer.Id);

        if (eventItem is null)
        {
            await transaction.RollbackAsync();
            return EventNotFound();
        }

        if (eventItem.Status != EventStatus.Draft)
        {
            await transaction.RollbackAsync();

            TempData["ErrorMessage"] = "Only a Draft Event can be permanently deleted.";

            return RedirectToAction(nameof(Manage));
        }

        var hasCurrentRegistrations = await _context.Registrations.AnyAsync(registration =>
            registration.EventId == eventItem.Id);

        if (hasCurrentRegistrations)
        {
            await transaction.RollbackAsync();

            TempData["ErrorMessage"] = "This Draft Event cannot be deleted while current Registrations exist.";

            return RedirectToAction(nameof(Manage));
        }

        _context.Events.Remove(eventItem);

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        TempData["StatusMessage"] = $"{eventItem.Title} was permanently deleted.";

        return RedirectToAction(nameof(Manage));
    }

    [HttpGet]
    [Authorize(Roles = RoleNames.Organizer)]
    public async Task<IActionResult> Registrations(int id)
    {
        var organizer = await _userManager.GetUserAsync(User);

        if (organizer is null)
        {
            return Challenge();
        }

        var hasAdministratorAccess = User.IsInRole(RoleNames.Administrator);
        var eventInfo = await _context.Events
            .AsNoTracking()
            .Where(eventItem => eventItem.Id == id &&
                (eventItem.OrganizerId == organizer.Id || hasAdministratorAccess))
            .Select(eventItem => new { eventItem.Id, eventItem.Title, eventItem.Capacity })
            .SingleOrDefaultAsync();

        if (eventInfo is null)
        {
            _logger.LogInformation(
                "Security action {Action} by {ActorId} on {TargetType}/{TargetId}: {Outcome}; trace {TraceId}",
                "OrganizerRosterAccess", organizer.Id, "Event", id, "DeniedOrNotFound", HttpContext.TraceIdentifier);
            return EventNotFound();
        }

        _logger.LogInformation(
            "Security action {Action} by {ActorId} on {TargetType}/{TargetId}: {Outcome}; trace {TraceId}",
            "OrganizerRosterAccess", organizer.Id, "Event", eventInfo.Id, "Succeeded", HttpContext.TraceIdentifier);

        var participants = await _context.Registrations
            .AsNoTracking()
            .Where(registration => registration.EventId == eventInfo.Id)
            .OrderBy(registration => registration.CreatedAt)
            .ThenBy(registration => registration.Id)
            .Select(registration => new OrganizerRegistrationParticipantViewModel
            {
                DisplayName = registration.User.DisplayName,
                Email = registration.User.Email ?? string.Empty,
                RegisteredAt = registration.CreatedAt
            })
            .ToListAsync();

        var count = participants.Count;
        return View(new OrganizerRegistrationViewModel
        {
            EventId = eventInfo.Id,
            EventTitle = eventInfo.Title,
            Capacity = eventInfo.Capacity,
            CurrentRegistrationCount = count,
            RemainingCapacity = Math.Max(0, eventInfo.Capacity - count),
            Participants = participants
        });
    }
}
