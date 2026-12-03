using System.Security.Claims;
using System.Text.Json;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using AriesMagicAppointmentSystem.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace AriesMagicAppointmentSystem.Controllers
{
    public class BookingsController : Controller
    {
        public const string CurrentTermsVersion = "2026-12-03-v4";
        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IHistoryService _historyService;
        private readonly IVenueDistanceService _venueDistanceService;
        private readonly IGeocodingService _geocodingService;
        private readonly IPaymentFinancialService _financialService;
        private readonly ISystemActivityService _activityService;
        private const int MaxRemovedInclusions = 2;
        private const decimal FixedInclusionDeduction = 2000m;
        private const decimal FixedRequiredDownpayment = 2000m;

        public BookingsController(
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            IHistoryService historyService,
            IVenueDistanceService venueDistanceService,
            IGeocodingService geocodingService,
            IPaymentFinancialService financialService,
            ISystemActivityService activityService)
        {
            _context = context;
            _userManager = userManager;
            _historyService = historyService;
            _venueDistanceService = venueDistanceService;
            _geocodingService = geocodingService;
            _financialService = financialService;
            _activityService = activityService;
        }

        [Authorize(Roles = "Staff,Owner")]
        public IActionResult Pending()
        {
            return RedirectToAction(nameof(Index), new { bookingStatus = "Pending" });
        }

        [Authorize(Roles = "Staff,Owner")]
        public async Task<IActionResult> Index(string? search, string? bookingStatus, string? paymentStatus, DateTime? eventDate, int? serviceId, int page = 1, int pageSize = 10, string? sortBy = null)
        {
            // Lazily flip any bookings whose event has already ended into Completed/archived
            // before we build this list, so nothing that has already happened lingers here.
            await _historyService.ArchiveDueBookingsAsync();
            var isStaff = User.IsInRole("Staff");

            var bookingsQuery = _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .Where(b => b.Status != BookingStatus.Completed)
                .AsQueryable();

            if (isStaff)
            {
                // Action queue, not a second payment-verification or historical booking list.
                // Keep pending venue-review and customer-acceptance records discoverable,
                // but never expose Owner-only payment states here.
                bookingsQuery = bookingsQuery.Where(b => b.Status == BookingStatus.Pending);
                // Staff has one actionable Pending queue; sorting is the only
                // selectable list filter. Legacy bookingStatus URLs are ignored.
                bookingStatus = "AllRequests";
                // This date filter was intentionally removed from the Staff UI.
                eventDate = null;
                serviceId = null;
                sortBy = sortBy == "oldest" ? "oldest" : "newest";
                ViewBag.StaffSort = sortBy;
            }
            else if (!string.IsNullOrWhiteSpace(bookingStatus) && bookingStatus != "All")
            {
                bookingsQuery = bookingsQuery.Where(b => b.Status == bookingStatus);
            }

            if (eventDate.HasValue)
            {
                bookingsQuery = bookingsQuery.Where(b => b.EventDate.Date == eventDate.Value.Date);
            }

            if (serviceId.HasValue)
            {
                bookingsQuery = bookingsQuery.Where(b => b.ServiceId == serviceId.Value);
            }

            search = search?.Trim();
            pageSize = 5; // Round 3 fixed page size, unrelated filters remain database-backed.
            page = Math.Max(1, page);
            int totalCount;
            var staffHasAnyRequests = false;
            List<Booking> bookings;
            if (isStaff)
            {
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var term = search.Length > 100 ? search[..100] : search;
                    search = term;
                    // Keep Booking ID search correct (BK-year-id) without fetching the full queue.
                    if (term.StartsWith("BK-", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = term.Split('-', 3);
                        if (parts.Length >= 2 && int.TryParse(parts[1], out var year))
                        {
                            bookingsQuery = bookingsQuery.Where(b => b.CreatedAt.Year == year);
                            if (parts.Length == 3 && int.TryParse(parts[2], out var bookingId))
                                bookingsQuery = bookingsQuery.Where(b => b.Id == bookingId);
                            else if (parts.Length == 3 && parts[2].Length > 0)
                            {
                                var suffix = parts[2].TrimStart('0');
                                if (suffix.Length == 0) suffix = "0";
                                bookingsQuery = bookingsQuery.Where(b => b.Id.ToString().Contains(suffix));
                            }
                        }
                        else
                            bookingsQuery = bookingsQuery.Where(b => false);
                    }
                    else
                    {
                        bookingsQuery = bookingsQuery.Where(b =>
                            b.Id.ToString().Contains(term)
                            || (b.Client != null && (b.Client.FullName.Contains(term) || b.Client.Email.Contains(term)))
                            || (b.Service != null && b.Service.Name.Contains(term))
                            || b.PartyVenue.Contains(term));
                    }
                }
                totalCount = await bookingsQuery.CountAsync();
                if (totalCount == 0 && !string.IsNullOrWhiteSpace(search))
                {
                    // Only perform this extra existence query for an empty Staff search.
                    staffHasAnyRequests = await _context.Bookings.AsNoTracking()
                        .AnyAsync(b => b.Status == BookingStatus.Pending);
                }
                var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
                page = Math.Min(page, totalPages);
                bookings = await (sortBy == "oldest"
                    ? bookingsQuery.OrderBy(b => b.CreatedAt).ThenBy(b => b.Id)
                    : bookingsQuery.OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id))
                    .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
            }
            else
            {
                bookings = await bookingsQuery.OrderByDescending(b => b.CreatedAt).ToListAsync();
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var lowered = search.ToLowerInvariant();
                    bookings = bookings.Where(b =>
                        $"BK-{b.CreatedAt.Year}-{b.Id:D3}".Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        (b.Client?.FullName?.ToLowerInvariant().Contains(lowered) ?? false) ||
                        (b.Client?.Email?.ToLowerInvariant().Contains(lowered) ?? false) ||
                        (b.Service?.Name?.ToLowerInvariant().Contains(lowered) ?? false)
                    ).ToList();
                }
                totalCount = bookings.Count;
            }
            var bookingFinancials = await _financialService.GetSummariesAsync(bookings.Select(b => b.Id));
            var rows = bookings.Select(b =>
            {
                var latestPaymentStatus = bookingFinancials.TryGetValue(b.Id, out var financial)
                    ? financial.PaymentStatus
                    : BookingPaymentState.Unpaid;

                return new BookingManagementRowViewModel
                {
                    Id = b.Id,
                    BookingCode = $"BK-{b.CreatedAt.Year}-{b.Id:D3}",
                    ClientName = b.Client?.FullName ?? "N/A",
                    ServiceName = b.Service?.Name ?? "N/A",
                    EventDate = b.EventDate,
                    StartTime = b.StartTime,
                    EndTime = b.EndTime,
                    VenueAddress = b.PartyVenue,
                    IsServiceable = b.IsServiceable,
                    BookingStatus = b.Status,
                    PaymentStatus = latestPaymentStatus,
                    InternalNotes = b.InternalNotes,
                    DistanceKm = b.DistanceKm,
                    ServiceZone = b.ServiceZone,
                    TravelFee = b.TravelFee,
                    RequiresManualReview = b.RequiresManualReview,
                    TravelFeeStatus = b.TravelFeeStatus
                };
            }).ToList();

            if (!isStaff && !string.IsNullOrWhiteSpace(paymentStatus) && paymentStatus != "All")
            {
                rows = rows.Where(r => r.PaymentStatus == paymentStatus).ToList();
            }

            var viewModel = new BookingManagementViewModel
            {
                Search = search,
                Page = page,
                PageSize = pageSize,
                TotalCount = totalCount,
                StaffHasAnyRequests = staffHasAnyRequests,
                BookingStatus = bookingStatus ?? "All",
                PaymentStatus = paymentStatus ?? "All",
                EventDate = eventDate,
                ServiceId = serviceId,
                AvailableServices = await _context.Services
                    .AsNoTracking()
                    .Where(s => !s.IsArchived)
                    .OrderBy(s => s.Name)
                    .ToListAsync(),
                Bookings = rows
            };

            return isStaff ? View("StaffIndex", viewModel) : View(viewModel);
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
        public async Task<IActionResult> SearchVenue(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return Json(Array.Empty<object>());

            try
            {
                var results = await _geocodingService.SearchAsync(query);
                return Json(results.Select(r => new
                {
                    displayName = r.DisplayName,
                    latitude = r.Latitude,
                    longitude = r.Longitude,
                    isPrecise = r.IsPrecise
                }));
            }
            catch
            {
                return StatusCode(503, new { message = "Venue search is temporarily unavailable." });
            }
        }

        private sealed record VenueEvaluation(
            string Address, string Method, double? Latitude, double? Longitude,
            VenueDistanceResult? Distance, string VerificationStatus, string FeeStatus,
            bool IsServiceable, string Message);

        private async Task<VenueEvaluation> EvaluateVenueAsync(
            string? venue, string? method, double? latitude, double? longitude,
            DateTime date, TimeSpan time, string? street = null, string? barangay = null,
            string? city = null, string? province = null, string? postal = null,
            string? venueName = null)
        {
            var selection = VenueLocationPolicy.IsMethod(method) ? method! : VenueLocationPolicy.Search;
            if (selection == VenueLocationPolicy.Manual)
            {
                if (!VenueLocationPolicy.SufficientManualAddress(street, barangay, city, province))
                    throw new ArgumentException("Enter a city, province, and a street, subdivision, or barangay.");
                var address = VenueLocationPolicy.FormatManualAddress(street, barangay, city, province, postal, venueName);
                if (address.Length > 500)
                    throw new ArgumentException("The address is too long. Shorten it and add directions in the optional field.");
                return new VenueEvaluation(address, selection, null, null, null,
                    VenueLocationPolicy.RequiresClarification, VenueLocationPolicy.PendingReview, false,
                    "Choose a precise search result or confirm an accurate map pin before continuing.");
            }

            if (string.IsNullOrWhiteSpace(venue) || venue.Length > 500)
                throw new ArgumentException("Enter a complete event address or choose manual entry.");

            if (!VenueLocationPolicy.HasCoordinatePair(latitude, longitude) ||
                !VenueLocationPolicy.InPhilippines(latitude!.Value, longitude!.Value))
            {
                if (selection == VenueLocationPolicy.MapPin)
                    throw new ArgumentException("Place your map pin within the Philippines and confirm its position.");
                // Never silently select the provider's first match as the exact venue.
                return new VenueEvaluation(venue.Trim(), selection, null, null, null,
                    VenueLocationPolicy.RequiresClarification, VenueLocationPolicy.PendingReview, false,
                    "Choose a precise address from the search results or confirm an accurate map pin.");
            }

            if (selection == VenueLocationPolicy.MapPin)
            {
                if (venue.Trim().Length < 5)
                    throw new ArgumentException("Enter a venue description for the confirmed map pin.");
                // The client explicitly declares the pin. Provider data is not proof of the
                // event venue, and an incomplete reverse result must not replace the pin or description.
                var distance = await CalculateVenueServiceabilityAsync(date, time, latitude.Value, longitude.Value);
                return new VenueEvaluation(venue.Trim(), selection, latitude, longitude, distance,
                    VenueLocationPolicy.ClientMapPin, VenueLocationPolicy.Calculated, distance.IsServiceable,
                    distance.IsServiceable ? "Client-confirmed map location." : GetVenueServiceabilityError(distance));
            }

            try
            {
                var matches = await _geocodingService.SearchAsync(venue.Trim());
                var selected = matches.FirstOrDefault(r =>
                    string.Equals(r.DisplayName.Trim(),venue.Trim(),StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.CountryCode, "ph", StringComparison.OrdinalIgnoreCase)
                    && Math.Abs(r.Latitude - latitude!.Value) < 0.0002
                    && Math.Abs(r.Longitude - longitude!.Value) < 0.0002);
                if (selected is null || !selected.IsPrecise)
                    return new VenueEvaluation(venue.Trim(), selection, latitude, longitude, null,
                        VenueLocationPolicy.RequiresClarification, VenueLocationPolicy.PendingReview, false,
                        "The location is approximate or could not be verified. Select a more precise address or confirm an accurate map pin.");
                var distance = await CalculateVenueServiceabilityAsync(date, time, selected.Latitude, selected.Longitude);
                return new VenueEvaluation(venue.Trim(), selection, selected.Latitude, selected.Longitude,
                    distance, VenueLocationPolicy.ProviderVerified, VenueLocationPolicy.Calculated,
                    distance.IsServiceable, distance.IsServiceable
                        ? "Customer confirmed a precise search result. Distance is an estimate, not a routed road distance."
                        : GetVenueServiceabilityError(distance));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                or System.Text.Json.JsonException or FormatException)
            {
                return new VenueEvaluation(venue.Trim(), selection, latitude, longitude, null,
                    VenueLocationPolicy.ProviderUnavailable, VenueLocationPolicy.PendingReview, false,
                    "Location verification is temporarily unavailable. Please try again.");
            }
        }

        [Authorize(Roles = "Client")]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CheckVenueServiceability(
            string? partyVenue, DateTime? eventDate, TimeSpan? startTime,
            string? venueSelectionMethod, double? venueLatitude, double? venueLongitude,
            string? manualStreet, string? manualBarangay, string? manualCity,
            string? manualProvince, string? manualPostalCode, string? manualVenueName,
            bool customerConfirmedLocation = false)
        {
            try
            {
                var error = ScheduleInputError(eventDate, startTime, FeedbackPolicy.BusinessNow.Date);
                if (!ModelState.IsValid || error != null)
                    return BadRequest(new { success=false, message=error ?? "Choose a valid event date and time." });
                if (venueSelectionMethod == VenueLocationPolicy.MapPin && !customerConfirmedLocation)
                    return UnprocessableEntity(new { success=false, message="Confirm the selected map pin before checking availability." });
                var eval = await EvaluateVenueAsync(partyVenue,venueSelectionMethod,
                    venueLatitude,venueLongitude,eventDate!.Value,startTime!.Value,
                    manualStreet,manualBarangay,manualCity,manualProvince,manualPostalCode,manualVenueName);
                var distance = eval.Distance;
                return Json(new
                {
                    success=true,
                    status=distance is null ? (eval.VerificationStatus == VenueLocationPolicy.ProviderUnavailable ? "PROVIDER_UNAVAILABLE" : "LOCATION_UNVERIFIED")
                        : distance.ServiceZone == "Zone D" ? "NOT_SERVICEABLE"
                        : !distance.HasSufficientTravelTime ? "SCHEDULE_UNAVAILABLE" : "SERVICEABLE",
                    displayName=eval.Address,
                    venueSelectionMethod=eval.Method,
                    latitude=eval.Latitude,
                    longitude=eval.Longitude,
                    locationVerificationStatus=eval.VerificationStatus,
                    travelFeeStatus=eval.FeeStatus,
                    travelFeePending=eval.FeeStatus==VenueLocationPolicy.PendingReview,
                    distanceKm=distance?.OriginLatitude != null ? distance.DistanceKm : (double?)null,
                    maximumServiceDistanceKm=distance?.MaximumServiceDistanceKm,
                    travelFee=distance != null && distance.ServiceZone != "Zone D" ? distance.TravelFee : (decimal?)null,
                    outsideCoverage=distance?.OriginLatitude != null && distance.ServiceZone == "Zone D",
                    travelTimeInsufficient=distance?.HasSufficientTravelTime == false,
                    serviceZone=distance?.ServiceZone,
                    isServiceable=eval.IsServiceable,
                    requiresManualReview=distance?.RequiresManualReview==true,
                    estimatedTravelTimeMinutes=distance?.EstimatedTravelTimeMinutes,
                    scheduleTravelTimeMinutes=distance?.ScheduleTravelTimeMinutes,
                    availableTravelTimeMinutes=distance?.AvailableTravelTimeMinutes,
                    usesPreviousEventLocation=distance?.UsesPreviousEventLocation ?? false,
                    serviceabilityReason=eval.Message,
                    scheduleTravelReason=distance?.ScheduleTravelReason,
                    startingPointName=distance?.UsesPreviousEventLocation==true
                        ? "Previous reserved booking" : distance?.StartingPointName
                });
            }
            catch (ArgumentException e)
            {
                return UnprocessableEntity(new { success=false, message=e.Message });
            }
            catch
            {
                return StatusCode(503,new { success=false,
                    message="Travel checks are temporarily unavailable. Please try again." });
            }
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        public async Task<IActionResult> CreateStepOne(int? serviceId, DateTime? date = null, TimeSpan? startTime = null)
        {
            var today = FeedbackPolicy.BusinessNow.Date;
            var prefill = ModelState.IsValid && ScheduleInputError(date, startTime, today) is null;
            if (!prefill)
            {
                ModelState.Remove(nameof(date));
                ModelState.Remove(nameof(startTime));
            }
            var user = await _userManager.GetUserAsync(User);
            return await ClientWizardViewAsync(new BookingStepTwoViewModel
            {
                EventDate = prefill ? date!.Value.Date : today,
                StartTime = prefill ? startTime!.Value : new TimeSpan(10, 0, 0),
                ContactPerson = user?.FullName ?? string.Empty,
                ContactNumber = user?.PhoneNumber ?? string.Empty,
                PaxCount = 1,
                ServiceId = serviceId ?? 0
            });
        }

        private async Task<IActionResult> ClientWizardViewAsync(BookingStepTwoViewModel model)
        {
            var user = await _userManager.GetUserAsync(User);
            model.ContactNumber = user?.PhoneNumber ?? string.Empty;
            ModelState.Remove(nameof(model.ContactNumber));
            var packages = await _context.Services.AsNoTracking().Include(s => s.Inclusions)
                .Where(s => !s.IsArchived).OrderBy(s => s.Price).ToListAsync();
            ViewBag.WizardPackages = packages;
            SetCreateStepOneViewBags();
            return View("Create", model);
        }

        private static string? ScheduleInputError(DateTime? date, TimeSpan? time, DateTime today)
        {
            if (!date.HasValue || !time.HasValue || time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))
                return "Choose a valid event date and start time.";
            if (date.Value.Date < today)
                return "Event date cannot be earlier than today.";
            if (date.Value.Date > today.AddYears(BookingRules.MaximumAdvanceYears))
                return $"Bookings can be requested up to {BookingRules.MaximumAdvanceYears} years in advance.";
            return null;
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> CheckScheduleAvailability(DateTime? date, TimeSpan? startTime, int? serviceId,
            bool suggest = false)
        {
            var today = FeedbackPolicy.BusinessNow.Date;
            var error = ScheduleInputError(date, startTime, today);
            if (!ModelState.IsValid || error != null)
                return Json(new { available = false, status = "invalid", message = error ?? "Choose a valid date and time." });

            var requested = date!.Value.Date.Add(startTime!.Value);
            var packages = await _context.Services.AsNoTracking()
                .Where(s => !s.IsArchived && (!serviceId.HasValue || serviceId <= 0 || s.Id == serviceId))
                .Select(s => new { s.Id, s.DurationInHours }).ToListAsync();
            var unavailableDates = (await GetUnavailableBookingDatesAsync()).ToHashSet();
            var firstDay = suggest ? requested.Date.AddDays(-7) : requested.Date;
            var lastDay = suggest ? requested.Date.AddDays(7) : requested.Date;
            var earliestEnd = firstDay.AddHours(-BookingRules.TurnaroundHours);
            var latestEnd = lastDay.AddDays(1).AddHours(packages.Select(p => p.DurationInHours).DefaultIfEmpty().Max() + BookingRules.TurnaroundHours);
            var occupied = await ScheduleOccupancy()
                .Where(b => b.EndTime > earliestEnd && b.StartTime < latestEnd)
                .Select(b => new { b.StartTime, b.EndTime }).ToListAsync();

            IEnumerable<int> AvailablePackages(DateTime start)
            {
                if (unavailableDates.Contains(start.ToString("yyyy-MM-dd")))
                    return Enumerable.Empty<int>();
                return packages.Where(p => !occupied.Any(b => OverlapsWithBuffer(start,
                    start.AddHours(p.DurationInHours), b.StartTime, b.EndTime))).Select(p => p.Id);
            }

            var availableIds = AvailablePackages(requested).ToArray();
            var available = availableIds.Length > 0;
            var longestRequestedDuration = packages.Select(p => p.DurationInHours).DefaultIfEmpty().Max();
            var pendingReviewEnd = requested.AddHours(longestRequestedDuration);
            var hasPendingReview = await _context.Bookings.AsNoTracking().AnyAsync(b =>
                b.Status == BookingStatus.Pending
                && b.EndTime > requested.AddHours(-BookingRules.TurnaroundHours)
                && b.StartTime < pendingReviewEnd.AddHours(BookingRules.TurnaroundHours));
            var alternatives = new List<object>();
            if (suggest && !available && packages.Count > 0)
            {
                var candidates = Enumerable.Range(-7, 15).Select(day => requested.AddDays(day))
                    .SelectMany(day => Enumerable.Range(-3, 7).Select(hour => day.AddHours(hour))
                        .Where(slot => slot.Date == day.Date))
                    .Where(slot => slot != requested && ScheduleInputError(slot.Date, slot.TimeOfDay, today) is null)
                    .OrderBy(slot => Math.Abs((slot - requested).Ticks)).ThenBy(slot => slot);
                foreach (var slot in candidates.Where(slot => AvailablePackages(slot).Any()).Take(3))
                    alternatives.Add(new { date = slot.ToString("yyyy-MM-dd"), time = slot.ToString("HH:mm:ss"),
                        label = slot.ToString("MMM d · h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-PH")) });
            }
            // Explain only the actual blocking category; never expose another client's details.
            string? reasonCode = null;
            string? unavailableMessage = null;
            if (!available)
            {
                if (unavailableDates.Contains(requested.ToString("yyyy-MM-dd")))
                {
                    var dateBlocked = await _context.BlockedDates.AsNoTracking()
                        .AnyAsync(b => b.Date.Date == requested.Date);
                    reasonCode = dateBlocked ? "date-blocked" : "daily-capacity";
                    unavailableMessage = dateBlocked
                        ? "We are not accepting bookings on this date. Please choose another date."
                        : "Our booking limit for this date has been reached. Please choose another date.";
                }
                else if (packages.Count == 0)
                {
                    reasonCode = "no-package";
                    unavailableMessage = "No active package is available for this request. Please choose another package or try again later.";
                }
                else if (packages.All(p => occupied.Any(b => requested < b.EndTime && requested.AddHours(p.DurationInHours) > b.StartTime)))
                {
                    reasonCode = "reserved-overlap";
                    unavailableMessage = "An existing reservation overlaps your requested event time. Please choose another date or time.";
                }
                else
                {
                    reasonCode = "turnaround-conflict";
                    unavailableMessage = "The available packages would overlap a reserved event or leave too little time between events. Please choose another start time or date.";
                }
            }
            var status = !available ? "unavailable" : hasPendingReview ? "pending-review" : "available";
            var message = status switch
            {
                "unavailable" => unavailableMessage ?? "Your selected schedule is unavailable.",
                "pending-review" => "A booking request for this time is awaiting administrative review. It is not a confirmed reservation.",
                _ => "No confirmed or payment-locked schedule conflict was found at the time of checking."
            };
            return Json(new { available, availableIds, alternatives, status, hasPendingReview, message, reasonCode });
        }

        [Authorize(Roles = "Client")]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateStepOne(BookingStepOneViewModel model)
        {
            SetCreateStepOneViewBags();
            var authenticatedClient = await _userManager.GetUserAsync(User);
            model.ContactNumber = authenticatedClient?.PhoneNumber ?? string.Empty;
            ModelState.Remove(nameof(model.ContactNumber));
            if (string.IsNullOrWhiteSpace(model.ContactNumber))
                ModelState.AddModelError(nameof(model.ContactNumber), "Add a registered contact number to your account before booking.");

            ViewBag.UnavailableDates = await GetUnavailableBookingDatesAsync();
            if (ScheduleInputError(model.EventDate, model.StartTime, FeedbackPolicy.BusinessNow.Date) is string scheduleError)
            {
                ModelState.AddModelError(nameof(model.EventDate), scheduleError);
                return View(model);
            }
            var requestedStart = model.EventDate.Date.Add(model.StartTime);
            var requestedEnd = requestedStart.AddHours(3);

            if (await HasBookingConflict(requestedStart, requestedEnd))
            {
                ModelState.AddModelError("StartTime", "The selected time conflicts with an existing booking.");
            }

            var isBlocked = await _context.BlockedDates
                .AnyAsync(x => x.Date.Date == model.EventDate.Date);

            if (isBlocked)
            {
                ModelState.AddModelError("EventDate", "This date is unavailable for booking.");
            }

            if (await HasReachedDailyConfirmedLimit(model.EventDate))
            {
                ModelState.AddModelError("EventDate", "This date has already reached the maximum number of bookings.");
            }

            ValidateEventSpecificFields(model);

            if (!string.IsNullOrWhiteSpace(model.PartyVenue))
            {
                try
                {
                    var matches = await _geocodingService.SearchAsync(model.PartyVenue);
                    var selected = matches.FirstOrDefault(r => r.IsPrecise
                        && string.Equals(r.DisplayName.Trim(), model.PartyVenue.Trim(), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(r.CountryCode, "ph", StringComparison.OrdinalIgnoreCase)
                        && VenueLocationPolicy.HasCoordinatePair(r.Latitude, r.Longitude)
                        && VenueLocationPolicy.InPhilippines(r.Latitude, r.Longitude));
                    if (selected == null)
                    {
                        ModelState.AddModelError(nameof(model.PartyVenue), "We could not find valid coordinates for this venue. Please enter a more complete address.");
                    }
                    else
                    {
                        model.PartyVenue = selected.DisplayName;
                        model.VenueLatitude = selected.Latitude;
                        model.VenueLongitude = selected.Longitude;
                        var distance = await CalculateVenueServiceabilityAsync(model.EventDate, model.StartTime, selected.Latitude, selected.Longitude);
                        model.DistanceKm = distance.DistanceKm;
                        model.TravelFee = distance.TravelFee;
                        model.IsServiceable = distance.IsServiceable;
                        model.ServiceZone = distance.ServiceZone;
                        model.RequiresManualReview = distance.RequiresManualReview;

                        if (!distance.IsServiceable)
                        {
                            ModelState.AddModelError(nameof(model.PartyVenue), GetVenueServiceabilityError(distance));
                        }
                    }
                }
                catch (Exception)
                {
                    ModelState.AddModelError(nameof(model.PartyVenue), "The venue could not be verified right now. Please try again.");
                }
            }

            if (!ModelState.IsValid)
            {
                return View(model);
            }

            TempData["StepOneData"] = JsonSerializer.Serialize(model);

            return RedirectToAction(nameof(CreateStepTwo));
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        public async Task<IActionResult> CreateStepTwo(int? serviceId)
        {
            if (TempData["StepOneData"] == null)
            {
                return RedirectToAction(nameof(CreateStepOne));
            }

            var stepOneJson = TempData["StepOneData"]?.ToString();

            if (string.IsNullOrWhiteSpace(stepOneJson))
            {
                return RedirectToAction(nameof(CreateStepOne));
            }

            var stepOneModel = JsonSerializer.Deserialize<BookingStepOneViewModel>(stepOneJson);

            if (stepOneModel == null)
            {
                return RedirectToAction(nameof(CreateStepOne));
            }

            TempData["StepOneData"] = stepOneJson;

            var packages = await _context.Services
                .Include(s => s.Inclusions)
                .Where(s => !s.IsArchived)
                .OrderBy(s => s.Name)
                .ToListAsync();

            if (!packages.Any())
            {
                TempData["Error"] = "No active packages are available yet. Please contact staff.";
                return RedirectToAction(nameof(CreateStepOne));
            }

            var selectedPackage = serviceId.HasValue
                ? packages.FirstOrDefault(p => p.Id == serviceId.Value) ?? packages.First()
                : packages.First();

            var model = new BookingStepTwoViewModel
            {
                EventType = stepOneModel.EventType,
                Motif = stepOneModel.Motif,
                EventDate = stepOneModel.EventDate,
                StartTime = stepOneModel.StartTime,
                PartyTheme = stepOneModel.PartyTheme,
                PartyVenue = stepOneModel.PartyVenue,
                VenueLatitude = stepOneModel.VenueLatitude,
                VenueLongitude = stepOneModel.VenueLongitude,
                DistanceKm = stepOneModel.DistanceKm,
                TravelFee = stepOneModel.TravelFee,
                IsServiceable = stepOneModel.IsServiceable,
                ServiceZone = stepOneModel.ServiceZone,
                RequiresManualReview = stepOneModel.RequiresManualReview,
                CelebrantName = stepOneModel.CelebrantName,
                Age = stepOneModel.Age,
                PaxCount = stepOneModel.PaxCount,
                ContactPerson = stepOneModel.ContactPerson,
                ContactNumber = stepOneModel.ContactNumber,

                ServiceId = selectedPackage.Id,
                PackageName = selectedPackage.Name,
                BasePrice = selectedPackage.Price,
                FinalPrice = selectedPackage.Price + stepOneModel.TravelFee,
                RequiredDownpayment = 2000,

                AvailablePackages = packages.Select(p => new ServiceOptionViewModel
                {
                    Id = p.Id,
                    Name = p.Name,
                    Price = p.Price
                }).ToList(),

                Inclusions = selectedPackage.Inclusions.Select(i => new PackageInclusionSelectionViewModel
                {
                    Id = i.Id,
                    Name = i.Name,
                    DeductionAmount = i.DeductionAmount,
                    IsRemovable = i.IsRemovable,
                    IsSelected = true
                }).ToList()
            };

            return View(model);
        }

        [Authorize(Roles = "Client")]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SubmitBooking(BookingStepTwoViewModel model)
        {
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var appUser = await _userManager.GetUserAsync(User);
            if (string.IsNullOrEmpty(appUserId) || appUser == null)
                return Challenge();

            // The submitted phone field is never authoritative. Persist the authenticated account value.
            model.ContactNumber = appUser.PhoneNumber ?? string.Empty;
            ModelState.Remove(nameof(model.ContactNumber));
            if (string.IsNullOrWhiteSpace(model.ContactNumber))
                ModelState.AddModelError(nameof(model.ContactNumber), "Add a registered contact number to your account before booking.");

            var packages = await _context.Services
                .Where(s => !s.IsArchived)
                .OrderBy(s => s.Name)
                .ToListAsync();

            model.AvailablePackages = packages.Select(p => new ServiceOptionViewModel
            {
                Id = p.Id,
                Name = p.Name,
                Price = p.Price
            }).ToList();

            var selectedPackage = await _context.Services
                .Include(s => s.Inclusions)
                .FirstOrDefaultAsync(s => s.Id == model.ServiceId && !s.IsArchived);

            if (selectedPackage == null)
            {
                ModelState.AddModelError("ServiceId", "Invalid package selected.");
                return await ClientWizardViewAsync(model);
            }

            if (ScheduleInputError(model.EventDate, model.StartTime, FeedbackPolicy.BusinessNow.Date) is string scheduleError)
            {
                ModelState.AddModelError(nameof(model.EventDate), scheduleError);
                return await ClientWizardViewAsync(model);
            }

            if (!model.CustomerConfirmedLocation)
            {
                ModelState.AddModelError(nameof(model.CustomerConfirmedLocation), "Confirm the selected location or manual address before submitting.");
                return await ClientWizardViewAsync(model);
            }
            if (!VenueLocationPolicy.IsMethod(model.VenueSelectionMethod))
            {
                ModelState.AddModelError(nameof(model.VenueSelectionMethod), "Choose a supported location method.");
                return await ClientWizardViewAsync(model);
            }
            // Never trust client-posted distance, price or serviceability. Search selections
            // are matched to the specific geocoder result and customer pins independently verified.
            VenueEvaluation evaluated;
            try
            {
                evaluated = await EvaluateVenueAsync(model.PartyVenue, model.VenueSelectionMethod,
                    model.VenueLatitude, model.VenueLongitude, model.EventDate, model.StartTime,
                    model.ManualStreet, model.ManualBarangay, model.ManualCity,
                    model.ManualProvince, model.ManualPostalCode, model.ManualVenueName);
            }
            catch (ArgumentException ex)
            {
                ModelState.AddModelError(nameof(model.PartyVenue), ex.Message);
                return await ClientWizardViewAsync(model);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                or System.Text.Json.JsonException or FormatException or InvalidOperationException)
            {
                ModelState.AddModelError(nameof(model.PartyVenue), "Location verification is temporarily unavailable. Please try again.");
                return await ClientWizardViewAsync(model);
            }
            if (evaluated.Distance is null || !evaluated.IsServiceable)
            {
                ModelState.AddModelError(nameof(model.PartyVenue), evaluated.Message);
                return await ClientWizardViewAsync(model);
            }
            model.PartyVenue = evaluated.Address;
            ModelState.Remove(nameof(model.PartyVenue));
            model.VenueLatitude = evaluated.Latitude;
            model.VenueLongitude = evaluated.Longitude;
            var venueDistance = evaluated.Distance;
            model.DistanceKm = venueDistance?.DistanceKm;
            model.TravelFee = venueDistance?.TravelFee ?? 0m;
            model.IsServiceable = evaluated.IsServiceable;
            model.ServiceZone = venueDistance?.ServiceZone;
            model.RequiresManualReview = evaluated.FeeStatus==VenueLocationPolicy.PendingReview
                || venueDistance?.RequiresManualReview==true;

            var isBlocked = await _context.BlockedDates
                .AnyAsync(x => x.Date.Date == model.EventDate.Date);

            if (isBlocked)
            {
                ModelState.AddModelError("EventDate", "This date is unavailable for booking.");
            }

            ValidateEventSpecificFields(model);

            var removedIds = model.RemovedInclusionIds ?? new List<int>();
            var allInclusions = selectedPackage.Inclusions.ToList();

            var validRemovedInclusions = allInclusions
                .Where(i => removedIds.Contains(i.Id) && i.IsRemovable)
                .ToList();

            if (validRemovedInclusions.Count > MaxRemovedInclusions)
            {
                ModelState.AddModelError(
                    "RemovedInclusionIds",
                    $"You can only remove up to {MaxRemovedInclusions} package inclusions.");
            }

            var totalDeduction = validRemovedInclusions.Any()
                ? FixedInclusionDeduction
                : 0m;

            var finalPrice = selectedPackage.Price - totalDeduction + (venueDistance?.TravelFee ?? 0m);

            if (finalPrice < 0)
            {
                finalPrice = 0;
            }

            model.PackageName = selectedPackage.Name;
            model.BasePrice = selectedPackage.Price;
            model.FinalPrice = finalPrice;
            model.RequiredDownpayment = FixedRequiredDownpayment;

            model.Inclusions = allInclusions.Select(i => new PackageInclusionSelectionViewModel
            {
                Id = i.Id,
                Name = i.Name,

                // Display fixed ₱2,000 deduction for removable inclusions.
                DeductionAmount = i.IsRemovable ? FixedInclusionDeduction : 0,

                IsRemovable = i.IsRemovable,
                IsSelected = !removedIds.Contains(i.Id)
            }).ToList();

            ModelState.Remove(nameof(model.PackageName));
            ModelState.Remove(nameof(model.AvailablePackages));
            ModelState.Remove(nameof(model.Inclusions));
            ModelState.Remove(nameof(model.BasePrice));
            ModelState.Remove(nameof(model.FinalPrice));
            ModelState.Remove(nameof(model.RequiredDownpayment));

            if (!model.AcceptTerms || !string.Equals(model.AcceptedTermsVersion, CurrentTermsVersion, StringComparison.Ordinal))
            {
                ModelState.AddModelError("AcceptTerms", "Please review and accept the current Terms and Conditions before submitting your booking.");
            }

            if (!ModelState.IsValid)
            {
                TempData["Error"] = string.Join(" | ",
                    ModelState.Values
                        .SelectMany(v => v.Errors)
                        .Select(e => e.ErrorMessage));

                return await ClientWizardViewAsync(model);
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var legacyClient = await _context.LegacyUsers
                .FirstOrDefaultAsync(u => u.Email == appUser.Email);

            if (legacyClient == null)
            {
                legacyClient = new User
                {
                    FullName = appUser.FullName,
                    Email = appUser.Email!,
                    PasswordHash = "IDENTITY_MANAGED",
                    Role = "Client"
                };

                _context.LegacyUsers.Add(legacyClient);
                await _context.SaveChangesAsync();
            }

            var startDateTime = model.EventDate.Date.Add(model.StartTime);
            var endDateTime = startDateTime.AddHours(selectedPackage.DurationInHours);

            var removedInclusionNames = validRemovedInclusions.OrderBy(i => i.Id).Select(i => i.Name).ToList();
            var removedInclusionsJson = JsonSerializer.Serialize(removedInclusionNames);
            // An exact replay of an active request is not another booking. The serializable
            // predicate also coordinates simultaneous retries without a new schema or lock service.
            var duplicateId = await _context.Bookings.AsNoTracking()
                .Where(b => b.ApplicationUserId == appUserId && b.ServiceId == selectedPackage.Id
                    && b.EventDate == model.EventDate.Date && b.StartTime == startDateTime && b.EndTime == endDateTime
                    && b.PartyVenue == model.PartyVenue && b.EventType == model.EventType && b.Motif == model.Motif
                    && b.PartyTheme == model.PartyTheme && b.CelebrantName == model.CelebrantName && b.Age == model.Age
                    && b.PaxCount == model.PaxCount && b.ContactPerson == model.ContactPerson && b.ContactNumber == model.ContactNumber
                    && b.RemovedInclusionsJson == removedInclusionsJson
                    && (b.Status == BookingStatus.Pending || b.Status == BookingStatus.AwaitingDownpayment
                        || b.Status == BookingStatus.AwaitingVerification || b.Status == BookingStatus.Confirmed))
                .Select(b => (int?)b.Id).FirstOrDefaultAsync();
            if (duplicateId.HasValue)
            {
                TempData["Success"] = "This booking request has already been submitted. Review its current status in My Bookings.";
                return RedirectToAction(nameof(MyBookings));
            }

            if (await _context.BlockedDates.AnyAsync(d => d.Date.Date == model.EventDate.Date) ||
                await HasReachedDailyConfirmedLimit(model.EventDate))
            {
                ModelState.AddModelError("", "This date is blocked or has reached its daily confirmed-booking limit.");
                return await ClientWizardViewAsync(model);
            }

            if (await HasBookingConflict(startDateTime, endDateTime))
            {
                ModelState.AddModelError("", "The selected time conflicts with an existing booking, including the 1-hour buffer.");
                return await ClientWizardViewAsync(model);
            }

            // The geocoder was consulted before this transaction. Recheck both neighboring
            // reservations against the verified coordinates without calling the provider under SQL locks.
            var routeCandidate = new Booking { EventDate = model.EventDate.Date, StartTime = startDateTime,
                EndTime = endDateTime, VenueLatitude = evaluated.Latitude, VenueLongitude = evaluated.Longitude };
            var routeReservations = await ScheduleOccupancy().Where(b => b.EventDate.Date == model.EventDate.Date).ToListAsync();
            var routeError = BookingSchedulePolicy.InsertionTravelError(routeCandidate, routeReservations, _venueDistanceService);
            if (routeError != null)
            {
                ModelState.AddModelError("", routeError);
                return await ClientWizardViewAsync(model);
            }

            var booking = new Booking
            {
                ClientId = legacyClient.Id,
                ApplicationUserId = appUserId,
                ServiceId = selectedPackage.Id,
                EventDate = model.EventDate.Date,
                StartTime = startDateTime,
                EndTime = endDateTime,
                Status = BookingStatus.Pending,
                CreatedAt = DateTime.Now,
                IsCompletedLocked = false,

                EventType = model.EventType,
                Motif = model.Motif ?? string.Empty,
                PartyTheme = model.PartyTheme,
                PartyVenue = model.PartyVenue,
                VenueLatitude = model.VenueLatitude,
                VenueLongitude = model.VenueLongitude,
                DistanceKm = venueDistance?.DistanceKm,
                TravelFee = venueDistance?.TravelFee ?? 0m,
                IsServiceable = evaluated.IsServiceable,
                ServiceZone = venueDistance?.ServiceZone,
                RequiresManualReview = model.RequiresManualReview,
                VenueSelectionMethod = evaluated.Method,
                VenueVerificationStatus = evaluated.VerificationStatus,
                TravelFeeStatus = evaluated.FeeStatus,
                VenueDirections = model.VenueDirections?.Trim(),
                VenueManualDetails = evaluated.Method == VenueLocationPolicy.Manual ? evaluated.Address : null,
                CelebrantName = model.CelebrantName,
                Age = model.Age,
                PaxCount = model.PaxCount,
                ContactPerson = model.ContactPerson,
                ContactNumber = model.ContactNumber,

                PackageName = selectedPackage.Name,
                BasePrice = selectedPackage.Price,
                FinalPrice = finalPrice,
                RequiredDownpayment = FixedRequiredDownpayment,
                RemovedInclusionsJson = removedInclusionsJson,
                AcceptedTermsVersion = CurrentTermsVersion,
                TermsAcceptedAtUtc = DateTime.UtcNow
            };

            _context.Bookings.Add(booking);
            await _context.SaveChangesAsync();

            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.BookingCreated,
                Notes = $"Customer-provided location method: {evaluated.Method}; travel charge status: {evaluated.FeeStatus}; distance: {(venueDistance is null ? "pending" : $"{venueDistance.DistanceKm:N2} km")}; fee: {(venueDistance is null ? "pending" : $"PHP {venueDistance.TravelFee:N2}")}. Fee cannot be collected until location review and customer acceptance as required.",
                CreatedAt = DateTime.Now
            });

            var staffUsers = await _userManager.GetUsersInRoleAsync("Staff");
            var ownerUsers = await _userManager.GetUsersInRoleAsync("Owner");

            foreach (var staff in staffUsers)
            {
                _context.Notifications.Add(new Notification
                {
                    UserId = staff.Id,
                    Title = "New Booking Submitted",
                    Message = $"A new booking request was submitted by {appUser.FullName} for {booking.EventDate:MMMM dd, yyyy}.",
                    Link = $"/Bookings/Details/{booking.Id}",
                    IsRead = false,
                    CreatedAt = DateTime.Now
                });
            }

            foreach (var owner in ownerUsers.Where(x=>x.IsActive))
            {
                _context.Notifications.Add(new Notification
                {
                    UserId = owner.Id,
                    Title = "New Booking Submitted",
                    Message = $"A new booking request was submitted by {appUser.FullName} for {booking.EventDate:MMMM dd, yyyy}.",
                    Link = $"/Bookings/Details/{booking.Id}",
                    IsRead = false,
                    CreatedAt = DateTime.Now
                });
            }

            await _context.SaveChangesAsync();

            TempData["Success"] = "Your booking request was submitted successfully. Please wait for staff review before proceeding to the payment step.";
            await transaction.CommitAsync();
            return RedirectToAction(nameof(MyBookings));
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        public IActionResult Dashboard() => RedirectToAction(nameof(MyBookings));

        [Authorize(Roles = "Client")]
        public async Task<IActionResult> MyBookings()
        {
            // Reconcile after an idle host restart; the background worker also processes these.
            await HttpContext.RequestServices.GetRequiredService<IBookingExpirationService>()
                .ExpireOverdueBookingsAsync();
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var bookings = await _context.Bookings.AsNoTracking()
                .Include(b => b.Client)
                .Include(b => b.Service)
                .Include(b => b.Payments)
                .Include(b => b.RescheduleRequests)
                .AsSplitQuery()
                .Where(b => b.ApplicationUserId == appUserId)
                .OrderByDescending(b => b.CreatedAt)
                .ToListAsync();

            var unavailableBookingIds = await GetUnavailableBookingIdsAsync(bookings);

            ViewBag.UnavailableBookingIds = unavailableBookingIds;
            ViewBag.PaymentDeadlines = await InitialPaymentWindowPolicy.GetDeadlinesUtcAsync(
                _context, bookings.Select(b => b.Id));
            ViewBag.FinancialSummaries = await _financialService.GetSummariesAsync(bookings.Select(b => b.Id));

            return View(bookings);
        }
        private async Task<List<int>> GetUnavailableBookingIdsAsync(IEnumerable<Booking> bookings)
        {
            var lockedBookings = await PaymentLockedBookings().ToListAsync();

            var unavailableBookingIds = new List<int>();

            foreach (var booking in bookings)
            {
                if (booking.Status != BookingStatus.AwaitingDownpayment)
                    continue;

                var hasConflict = lockedBookings.Any(locked =>
                    locked.Id != booking.Id &&
                    booking.StartTime < locked.EndTime.AddHours(1) &&
                    booking.EndTime > locked.StartTime
                );

                if (hasConflict)
                {
                    unavailableBookingIds.Add(booking.Id);
                }
            }

            return unavailableBookingIds;
        }

        [Authorize(Roles = "Client,Staff,Owner")]
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null) return NotFound();
            await _historyService.ArchiveDueBookingsAsync();
            await HttpContext.RequestServices.GetRequiredService<IBookingExpirationService>()
                .ExpireOverdueBookingsAsync();

            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .Include(b => b.Payments)
                .ThenInclude(p => p.OcrVerifications)
                .Include(b => b.RescheduleRequests)
                .Include(b => b.TimelineEvents)
                .FirstOrDefaultAsync(b => b.Id == id && (!User.IsInRole("Client") || b.ApplicationUserId == User.FindFirstValue(ClaimTypes.NameIdentifier)));

            if (booking == null) return NotFound();
            ViewBag.PendingConfirmedChange = booking.Status == BookingStatus.Confirmed
                ? await ConfirmedBookingChangePolicy.PendingAsync(_context, booking.Id) : null;

            if (User.IsInRole("Staff") || User.IsInRole("Owner"))
            {
                ViewBag.CancellationRequestLinked = booking.CancellationRequestMessageId.HasValue
                    && await _context.Messages.AnyAsync(m => m.Id == booking.CancellationRequestMessageId
                        && m.SenderId == booking.CancellationRequestByUserId
                        && m.Conversation != null &&
                        ((m.Conversation.BookingId == booking.Id && m.Conversation.ConversationType == ConversationTypes.Booking)
                         || (m.RelatedBookingId == booking.Id &&
                             m.Conversation.ConversationType == ConversationTypes.ClientSupport &&
                             m.Conversation.SupportClientId == booking.ApplicationUserId)));
                ViewBag.CanCancelConfirmed = BookingCancellationPolicy.IsOwnerCandidate(booking, FeedbackPolicy.BusinessNow)
                    && !await BookingCancellationPolicy.HasOwnerCancellationConflictAsync(_context, booking.Id)
                    && !await PaymentCompetitionMutationGuard.HasUnallocatedClaimForDisplayAsync(_context, booking.Id, HttpContext.RequestAborted);
                if (User.IsInRole("Owner"))
                {
                    ViewBag.CanOwnerCancel = ViewBag.CanCancelConfirmed;
                    ViewBag.FinancialSummary = await _financialService.GetSummaryAsync(booking.Id);
                    ViewBag.OwnerRefunds = await _context.RefundRequests.AsNoTracking()
                        .Where(r => r.BookingId == booking.Id)
                        .OrderByDescending(r => r.RequestedAt).ToListAsync();
                }
                return User.IsInRole("Owner") ? View("OwnerDetails", booking) : View("StaffDetails", booking);
            }

            ViewBag.CanRequestReschedule = await ReschedulePolicy.EligibilityErrorAsync(_context, booking, true, true) == null;
            ViewBag.IsScheduleUnavailable = (await GetUnavailableBookingIdsAsync(new[] { booking })).Contains(booking.Id);
            ViewBag.PaymentDeadline = await InitialPaymentWindowPolicy.GetDeadlineUtcAsync(_context, booking.Id);
            ViewBag.FinancialSummary = await _financialService.GetSummaryAsync(booking.Id);
            var initialPayment = booking.Payments.Where(p => p.Status == PaymentStatus.Verified && p.InitialVerificationAtUtc.HasValue)
                .OrderBy(p => p.InitialVerificationAtUtc).FirstOrDefault();
            var deadline = initialPayment?.InitialVerificationAtUtc?.AddHours(24);
            ViewBag.CanDirectCancel = BookingCancellationPolicy.IsClientDirectCancellationAllowed(booking, initialPayment, DateTime.UtcNow)
                && !await BookingCancellationPolicy.HasOwnerCancellationConflictAsync(_context, booking.Id)
                && !await PaymentCompetitionMutationGuard.HasUnallocatedClaimForDisplayAsync(_context, booking.Id, HttpContext.RequestAborted);
            ViewBag.CancellationDeadline = deadline;
            ViewBag.CanRequestCancellationReview = deadline.HasValue && DateTime.UtcNow >= deadline.Value
                && ClientCancellableStatuses.Contains(booking.Status) && !booking.RefundEligible
                && !booking.Payments.Any(p => p.Status is PaymentStatus.Pending or PaymentStatus.AdditionalEvidenceRequired);
            ViewBag.CancellationConversationId = booking.CancellationRequestMessageId.HasValue
                ? await _context.Conversations.Where(c => c.SupportClientId == booking.ApplicationUserId &&
                    c.ConversationType == ConversationTypes.ClientSupport)
                    .Select(c => (int?)c.Id).FirstOrDefaultAsync()
                : null;
            ViewBag.HasRefundEligibility = booking.RefundEligible && booking.RefundEligibilityPaymentId.HasValue
                && !await _context.RefundRequests.AnyAsync(r => r.OriginalPaymentId == booking.RefundEligibilityPaymentId);
            if (User.IsInRole("Client"))
                ViewBag.ClientRefunds = await _context.RefundRequests.AsNoTracking()
                    .Where(r => r.BookingId == booking.Id).OrderByDescending(r => r.RequestedAt).ToListAsync();
            return View("ClientDetails", booking);
        }

        [HttpPost]
        [Authorize(Roles = "Staff,Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResolveVenue(int id, double? latitude, double? longitude,
            decimal? confirmedTravelFee, string? correctedAddress, string? reviewReason, bool confirmClientLocation = false)
        {
            var legacy = await _context.Bookings.AsNoTracking().Where(b=>b.Id==id)
                .Select(b=>new { b.VenueVerificationStatus, b.TravelFeeStatus }).FirstOrDefaultAsync();
            if (legacy == null) return NotFound();
            if (legacy.VenueVerificationStatus == null && VenueLocationPolicy.CanOpenPayment(legacy.TravelFeeStatus))
                return await AttestLegacyVenueAsync(id, latitude, longitude, correctedAddress, reviewReason, confirmClientLocation);
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var booking = await _context.Bookings.FirstOrDefaultAsync(x => x.Id == id);
            if (booking == null) return NotFound();
            if (booking.Status != BookingStatus.Pending ||
                booking.TravelFeeStatus is not (VenueLocationPolicy.PendingReview or VenueLocationPolicy.AwaitingCustomerAcceptance))
            {
                TempData["Error"]="Only pending location-review requests may be corrected.";
                return RedirectToAction(nameof(Details),new { id });
            }
            if (!VenueLocationPolicy.HasCoordinatePair(latitude,longitude) ||
                !VenueLocationPolicy.InPhilippines(latitude!.Value,longitude!.Value) ||
                string.IsNullOrWhiteSpace(reviewReason) || reviewReason.Trim().Length is < 10 or > 700 ||
                (correctedAddress is { Length: > 500 }) ||
                (confirmedTravelFee.HasValue && (confirmedTravelFee.Value < 0m || confirmedTravelFee.Value > 25000m
                    || confirmedTravelFee.Value != decimal.Round(confirmedTravelFee.Value,2))))
            {
                TempData["Error"]="Provide a valid Philippine venue pin, review reason (10-700 characters), and valid travel fee.";
                return RedirectToAction(nameof(Details),new { id });
            }
            var distance=await CalculateVenueServiceabilityAsync(booking.EventDate,booking.StartTime.TimeOfDay,latitude.Value,longitude.Value);
            if (!distance.IsServiceable)
            {
                TempData["Error"]=GetVenueServiceabilityError(distance);
                return RedirectToAction(nameof(Details),new { id });
            }
            // Staff resolve the location; the business-base bracket determines the fee.
            // Reject stale or forged override values rather than silently changing a quote.
            if (confirmedTravelFee.HasValue && confirmedTravelFee.Value != distance.TravelFee)
            {
                TempData["Error"]="The travel fee must match the fixed distance-based fee. Review the location and submit again.";
                return RedirectToAction(nameof(Details),new { id });
            }
            if (await _context.Payments.AnyAsync(x=>x.BookingId==id
                && (x.Status == PaymentStatus.Pending || x.Status == PaymentStatus.Verified || x.Status == PaymentStatus.AdditionalEvidenceRequired)))
            {
                TempData["Error"]="A payment already exists; location changes require a separate financial review.";
                return RedirectToAction(nameof(Details),new { id });
            }
            var oldTravelFee=booking.TravelFee;
            var approvedFee=distance.TravelFee;
            booking.TravelFee=approvedFee;
            booking.FinalPrice=Math.Max(0m,booking.FinalPrice-oldTravelFee+approvedFee);
            booking.DistanceKm=distance.DistanceKm;
            booking.VenueLatitude=latitude;
            booking.VenueLongitude=longitude;
            booking.IsServiceable=true;
            booking.ServiceZone=distance.ServiceZone;
            booking.RequiresManualReview=distance.RequiresManualReview;
            booking.VenueVerificationStatus=VenueLocationPolicy.StaffVerified;
            booking.TravelFeeStatus=VenueLocationPolicy.AwaitingCustomerAcceptance;
            booking.TravelQuoteAcceptedAtUtc=null;
            booking.VenueStaffReviewedAtUtc=DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(correctedAddress)) booking.PartyVenue=correctedAddress.Trim();
            var reviewer=User.FindFirstValue(ClaimTypes.NameIdentifier)??"Unknown";
            var note=$"[{DateTime.UtcNow:O}] Staff venue resolution by {reviewer}: {reviewReason.Trim()}; "
                + $"distance {distance.DistanceKm:N2} km; preliminary quote PHP {approvedFee:N2}; awaiting customer acceptance.";
            booking.InternalNotes=string.IsNullOrWhiteSpace(booking.InternalNotes)
                ? note : booking.InternalNotes+"\n"+note;
            if (!string.IsNullOrWhiteSpace(booking.ApplicationUserId))
                _context.Notifications.Add(new Notification {
                    UserId=booking.ApplicationUserId,
                    Title="Confirm your updated event location and travel quote",
                    Message="Staff reviewed your venue. Review and accept the updated travel fee and booking total before payment becomes available.",
                    Link=$"/Bookings/Details/{id}",IsRead=false,CreatedAt=DateTime.Now
                });
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            TempData["Success"]="Venue reviewed. The customer must accept the updated booking quote before Staff can approve payment.";
            return RedirectToAction(nameof(Details),new { id });
        }

        // Older bookings have no verification metadata. A privileged reviewer may attest
        // the client's actual location without repricing or changing the financial contract.
        private async Task<IActionResult> AttestLegacyVenueAsync(int id, double? latitude, double? longitude,
            string? address, string? reason, bool confirmed)
        {
            if (!confirmed || !VenueLocationPolicy.HasCoordinatePair(latitude, longitude)
                || !VenueLocationPolicy.InPhilippines(latitude!.Value, longitude!.Value)
                || string.IsNullOrWhiteSpace(address) || address.Trim().Length is < 5 or > 500
                || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length is < 10 or > 700)
            {
                TempData["Error"] = "Confirm the venue with the client and provide a valid Philippine pin, venue description, and review reason.";
                return RedirectToAction(nameof(Details), new { id });
            }
            var quote = _venueDistanceService.Calculate(latitude.Value, longitude.Value);
            if (!quote.IsServiceable)
            {
                TempData["Error"] = GetVenueServiceabilityError(quote);
                return RedirectToAction(nameof(Details), new { id });
            }
            var snapshot = await _context.Bookings.AsNoTracking().Where(b=>b.Id==id)
                .Select(b=>new { b.EventDate, b.StartTime, b.EndTime, b.Status }).FirstOrDefaultAsync();
            if (snapshot == null) return NotFound();
            if (snapshot.EndTime <= snapshot.StartTime || snapshot.Status is not (BookingStatus.Pending
                or BookingStatus.AwaitingDownpayment or BookingStatus.AwaitingVerification or BookingStatus.Confirmed))
            {
                TempData["Error"] = "This booking is not eligible for legacy venue confirmation.";
                return RedirectToAction(nameof(Details), new { id });
            }
            var slot = new Booking { EventDate=snapshot.EventDate, StartTime=snapshot.StartTime, EndTime=snapshot.EndTime };
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var scheduleLock = HttpContext.RequestServices.GetRequiredService<IScheduleApplicationLock>();
            foreach (var date in BookingSchedulePolicy.LockDates(slot).Distinct().OrderBy(d=>d))
            {
                var acquired=await scheduleLock.AcquireAsync(date,HttpContext.RequestAborted);
                if (!acquired.Acquired)
                {
                    TempData["Error"] = acquired.ErrorMessage ?? "The schedule is being updated. Please try again.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }
            var booking=await _context.Bookings.FirstOrDefaultAsync(b=>b.Id==id);
            if (booking == null) return NotFound();
            if (booking.EventDate!=snapshot.EventDate || booking.StartTime!=snapshot.StartTime
                || booking.EndTime!=snapshot.EndTime || booking.Status!=snapshot.Status
                || booking.VenueVerificationStatus!=null || !VenueLocationPolicy.CanOpenPayment(booking.TravelFeeStatus))
            {
                TempData["Error"] = "The booking changed while it was being reviewed. Refresh and try again.";
                return RedirectToAction(nameof(Details), new { id });
            }
            if (await PaymentCompetitionMutationGuard.HasUnallocatedClaimAsync(_context, id, HttpContext.RequestAborted))
            {
                TempData["Error"] = "The payment claim is still being reviewed. Resolve it before changing the venue.";
                return RedirectToAction(nameof(Details), new { id });
            }
            var occupied = BookingSchedulePolicy.ScheduleOccupancy(_context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking());
            if (await BookingSchedulePolicy.Conflicts(occupied,id,booking.StartTime,booking.EndTime).AnyAsync())
            {
                TempData["Error"] = "The current schedule conflicts with another reserved booking. Resolve the schedule before confirming this venue.";
                return RedirectToAction(nameof(Details), new { id });
            }
            var candidate=new Booking { Id=id, EventDate=booking.EventDate, StartTime=booking.StartTime, EndTime=booking.EndTime,
                VenueLatitude=latitude, VenueLongitude=longitude };
            var peers=await occupied.Where(b=>b.Id!=id && b.EventDate.Date==booking.EventDate.Date).ToListAsync();
            var routeError=BookingSchedulePolicy.InsertionTravelError(candidate,peers,_venueDistanceService);
            if (routeError!=null)
            {
                TempData["Error"] = routeError;
                return RedirectToAction(nameof(Details), new { id });
            }
            var actor=User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Unknown";
            var at=DateTime.UtcNow;
            booking.PartyVenue=address.Trim();
            booking.VenueLatitude=latitude;
            booking.VenueLongitude=longitude;
            booking.DistanceKm=quote.DistanceKm;
            booking.ServiceZone=quote.ServiceZone;
            booking.IsServiceable=true;
            booking.RequiresManualReview=false;
            booking.VenueVerificationStatus=VenueLocationPolicy.StaffVerified;
            booking.VenueStaffReviewedAtUtc=at;
            // Deliberately leave TravelFeeStatus, TravelFee, FinalPrice, status and payments unchanged.
            var note=$"[{at:O}] Legacy venue confirmed with client by {actor}: {reason.Trim()} (straight-line distance {quote.DistanceKm:N2} km). Existing financial terms preserved.";
            booking.InternalNotes=string.IsNullOrWhiteSpace(booking.InternalNotes) ? note : booking.InternalNotes+"\n"+note;
            _context.BookingTimelines.Add(new BookingTimeline { BookingId=id, EventType="LegacyVenueReviewed",
                Notes=note, CreatedAt=at });
            await _context.SaveChangesAsync();
            await _activityService.LogAsync(SystemActivityType.BookingVenueReviewed,
                $"Legacy booking #{id} venue confirmed with client; existing financial terms preserved.",
                actor, User.Identity?.Name, id.ToString(), "Booking", new { BookingId=id, ReviewReason=reason.Trim(),
                    Latitude=latitude, Longitude=longitude, DistanceKm=quote.DistanceKm, TimestampUtc=at });
            await transaction.CommitAsync();
            TempData["Success"] = "Venue confirmed. The existing booking status, price, and payments were preserved.";
            return RedirectToAction(nameof(Details), new { id });
        }

        [HttpPost]
        [Authorize(Roles = "Client")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AcceptVenueQuote(int id, decimal quotedTotal, bool acceptTravelQuote)
        {
            await using var transaction=await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var userId=User.FindFirstValue(ClaimTypes.NameIdentifier);
            var booking=await _context.Bookings.FirstOrDefaultAsync(b=>b.Id==id&&b.ApplicationUserId==userId);
            if (booking==null) return NotFound();
            if (booking.Status!=BookingStatus.Pending ||
                booking.TravelFeeStatus!=VenueLocationPolicy.AwaitingCustomerAcceptance ||
                !acceptTravelQuote || quotedTotal!=booking.FinalPrice || !booking.IsServiceable)
            {
                TempData["Error"]="This quote has changed or needs review. Check the latest total before accepting.";
                return RedirectToAction(nameof(Details),new { id });
            }
            booking.TravelFeeStatus=VenueLocationPolicy.Accepted;
            booking.TravelQuoteAcceptedAtUtc=DateTime.UtcNow;
            var staff=await _userManager.GetUsersInRoleAsync("Staff");
            var owners=await _userManager.GetUsersInRoleAsync("Owner");
            foreach(var person in staff.Concat(owners).DistinctBy(x=>x.Id))
                _context.Notifications.Add(new Notification {
                    UserId=person.Id,Title="Customer accepted revised venue quote",
                    Message=$"Booking #{id} location and travel quote were accepted; Staff may continue reviewing the booking.",
                    Link=$"/Bookings/Details/{id}",IsRead=false,CreatedAt=DateTime.Now
                });
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            TempData["Success"]="You accepted the reviewed travel quote. Staff can now continue evaluating your booking.";
            return RedirectToAction(nameof(Details),new { id });
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> Approve(int? id)
        {
            if (id == null) return NotFound();

            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null) return NotFound();

            if (booking.Status != BookingStatus.Pending)
            {
                TempData["Error"] = "Only pending bookings can be approved.";
                return RedirectToAction(nameof(Index));
            }

            return View(booking);
        }

        [HttpPost, ActionName("Approve")]
        [Authorize(Roles = "Staff,Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ApproveConfirmed(int id, string? internalNote)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null) return NotFound();

            if (booking.Status != BookingStatus.Pending)
            {
                TempData["Error"] = "Only pending bookings can be approved.";
                return RedirectToAction(nameof(Index));
            }

            if (!VenueLocationPolicy.CanOpenPayment(booking, _venueDistanceService))
            {
                TempData["Error"]="The venue and travel quote must be reviewed and accepted before payment can be enabled.";
                return RedirectToAction(nameof(Details),new { id });
            }
            if (await _context.BlockedDates.AnyAsync(d => d.Date.Date == booking.EventDate.Date)
                || await HasReachedDailyConfirmedLimit(booking.EventDate)
                || await HasBookingConflict(booking.StartTime, booking.EndTime, booking.Id))
            {
                TempData["Error"] = "This schedule is no longer available. Resolve the schedule before opening payment.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var now = DateTime.Now;
            var staffUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Unknown";
            var staffAccount = await _userManager.GetUserAsync(User);
            var staffName = staffAccount?.FullName ?? User.Identity?.Name ?? "Unknown";
            var cleanNote = string.IsNullOrWhiteSpace(internalNote) ? null : internalNote.Trim();
            if (cleanNote != null)
            {
                var noteEntry = $"[{now:yyyy-MM-dd hh:mm tt}] Approved by {staffName}: {cleanNote}";
                booking.InternalNotes = string.IsNullOrWhiteSpace(booking.InternalNotes) ? noteEntry : $"{booking.InternalNotes}\n{noteEntry}";
            }

            booking.Status = BookingStatus.AwaitingDownpayment;
            var paymentOpensAtUtc = DateTime.UtcNow;
            var paymentDeadlineUtc = paymentOpensAtUtc.Add(InitialPaymentWindowPolicy.Duration);
            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.PaymentWindowOpened,
                Notes = $"Staff approval opened payment at {paymentOpensAtUtc:O}; deadline {paymentDeadlineUtc:O}.",
                CreatedAt = paymentOpensAtUtc
            });

            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.BookingApproved,
                Notes = "Booking was approved and is now awaiting downpayment.",
                CreatedAt = DateTime.Now
            });

            if (!string.IsNullOrWhiteSpace(booking.ApplicationUserId))
            {
                _context.Notifications.Add(new Notification
                {
                    UserId = booking.ApplicationUserId,
                    Title = "Booking Approved",
                    Message = $"Your booking for {booking.EventDate:MMMM dd, yyyy} was approved. Upload a valid initial payment proof by {InitialPaymentWindowPolicy.FormatManila(paymentDeadlineUtc)} or the request will expire. Owner verification can follow after timely submission.",
                    Link = "/Bookings/MyBookings",
                    IsRead = false,
                    CreatedAt = DateTime.Now
                });
            }

            await _context.SaveChangesAsync();
            await _activityService.LogAsync(SystemActivityType.BookingApproved,
                $"Booking #{booking.Id} approved during Staff review.", staffUserId, staffName,
                booking.Id.ToString(), "Booking", new { BookingId = booking.Id, Note = cleanNote, StaffUserId = staffUserId, StaffName = staffName, ActionTaken = "Approved", PreviousStatus = BookingStatus.Pending, NewStatus = BookingStatus.AwaitingDownpayment, Timestamp = now });
            await transaction.CommitAsync();
            TempData["Success"] = $"Booking approved. Client payment proof is due by {InitialPaymentWindowPolicy.FormatManila(paymentDeadlineUtc)}.";
            return RedirectToAction(nameof(Index));
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> Decline(int? id)
        {
            if (id == null) return NotFound();

            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null) return NotFound();

            if (booking.Status != BookingStatus.Pending)
            {
                TempData["Error"] = "Only pending bookings can be declined.";
                return RedirectToAction(nameof(Index));
            }

            return View(booking);
        }

        [HttpPost, ActionName("Decline")]
        [Authorize(Roles = "Staff,Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeclineConfirmed(int id, string? internalNote)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null) return NotFound();

            if (booking.Status != BookingStatus.Pending)
            {
                TempData["Error"] = "Only pending bookings can be declined.";
                return RedirectToAction(nameof(Index));
            }

            var now = DateTime.Now;
            var staffUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Unknown";
            var staffAccount = await _userManager.GetUserAsync(User);
            var staffName = staffAccount?.FullName ?? User.Identity?.Name ?? "Unknown";
            var cleanNote = string.IsNullOrWhiteSpace(internalNote) ? null : internalNote.Trim();
            if (cleanNote != null)
            {
                var noteEntry = $"[{now:yyyy-MM-dd hh:mm tt}] Declined by {staffName}: {cleanNote}";
                booking.InternalNotes = string.IsNullOrWhiteSpace(booking.InternalNotes) ? noteEntry : $"{booking.InternalNotes}\n{noteEntry}";
            }

            booking.Status = BookingStatus.Declined;
            booking.TrashReason = TrashReason.RejectedByAdmin;
            booking.TrashNotes = "Booking was declined during Staff review.";
            booking.ArchivedAt = DateTime.UtcNow;

            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.BookingDeclined,
                Notes = "Booking was declined.",
                CreatedAt = DateTime.Now
            });

            if (!string.IsNullOrWhiteSpace(booking.ApplicationUserId))
            {
                _context.Notifications.Add(new Notification
                {
                    UserId = booking.ApplicationUserId,
                    Title = "Booking Declined",
                    Message = $"Your booking for {booking.EventDate:MMMM dd, yyyy} was declined.",
                    Link = "/Bookings/MyBookings",
                    IsRead = false,
                    CreatedAt = DateTime.Now
                });
            }

            await _context.SaveChangesAsync();
            await _activityService.LogAsync(SystemActivityType.BookingDeclined,
                $"Booking #{booking.Id} declined during Staff review.", staffUserId, staffName,
                booking.Id.ToString(), "Booking", new { BookingId = booking.Id, Note = cleanNote, StaffUserId = staffUserId, StaffName = staffName, ActionTaken = "Declined", PreviousStatus = BookingStatus.Pending, NewStatus = BookingStatus.Declined, Timestamp = now });
            await transaction.CommitAsync();
            TempData["Success"] = "Booking declined.";
            return RedirectToAction(nameof(Index));
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> AddNote(int? id)
        {
            if (id == null) return NotFound();

            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null) return NotFound();

            return View(booking);
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddNote(int id, string? internalNotes)
        {
            var booking = await _context.Bookings.FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null) return NotFound();

            booking.InternalNotes = internalNotes;
            await _context.SaveChangesAsync();

            TempData["Success"] = "Internal note saved.";
            return RedirectToAction(nameof(Index));
        }


        [Authorize(Roles = "Client")]
        public IActionResult Create()
        {
            return RedirectToAction(nameof(CreateStepOne));
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public Task<IActionResult> CancelAsOwner(int id, string? reason, bool fromDashboard = false) =>
            CancelConfirmedInternallyAsync(id, reason, "Owner", BookingCancellationPolicy.OwnerCancellationSource, fromDashboard);

        [HttpPost]
        [Authorize(Roles = "Staff")]
        [ValidateAntiForgeryToken]
        public Task<IActionResult> CancelAsStaff(int id, string? reason) =>
            CancelConfirmedInternallyAsync(id, reason, "Staff", BookingCancellationPolicy.StaffCancellationSource, false);

        private async Task<IActionResult> CancelConfirmedInternallyAsync(int id, string? reason, string actorRole, string source, bool fromDashboard)
        {
            IActionResult ReturnToBooking() => fromDashboard
                ? RedirectToAction(nameof(DashboardController.Owner), "Dashboard")
                : RedirectToAction(nameof(Details), new { id });

            var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(actorId))
                return Challenge();

            reason = reason?.Trim();
            if (reason == null || reason.Length is < BookingCancellationPolicy.MinimumReasonLength or > BookingCancellationPolicy.MaximumReasonLength
                || !reason.Any(char.IsLetterOrDigit))
            {
                TempData["Error"] = "Enter a meaningful cancellation reason between 8 and 1,000 characters.";
                return ReturnToBooking();
            }

            // Establish the date-lock footprint without holding database locks, then recheck it
            // after acquiring the transaction-owned schedule locks.
            var snapshot = await _context.Bookings.AsNoTracking().Where(b => b.Id == id)
                .Select(b => new { b.EventDate, b.StartTime, b.EndTime }).SingleOrDefaultAsync();
            if (snapshot == null) return NotFound();
            var slot = new Booking { EventDate = snapshot.EventDate, StartTime = snapshot.StartTime, EndTime = snapshot.EndTime };
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var scheduleLock = HttpContext.RequestServices.GetRequiredService<IScheduleApplicationLock>();
            foreach (var date in BookingSchedulePolicy.LockDates(slot).Distinct().OrderBy(d => d))
            {
                var acquired = await scheduleLock.AcquireAsync(date, HttpContext.RequestAborted);
                if (!acquired.Acquired)
                {
                    TempData["Error"] = acquired.ErrorMessage ?? "Schedule is being updated. Please try again.";
                    return ReturnToBooking();
                }
            }
            var booking = await _context.Bookings.Include(b => b.Payments).SingleOrDefaultAsync(b => b.Id == id);
            if (booking == null)
                return NotFound();
            if (booking.EventDate != snapshot.EventDate || booking.StartTime != snapshot.StartTime || booking.EndTime != snapshot.EndTime
                || !BookingCancellationPolicy.IsOwnerCandidate(booking, FeedbackPolicy.BusinessNow)
                || await PaymentCompetitionMutationGuard.HasUnallocatedClaimAsync(_context, booking.Id, HttpContext.RequestAborted)
                || await BookingCancellationPolicy.HasOwnerCancellationConflictAsync(_context, booking.Id))
            {
                TempData["Error"] = "This booking is no longer eligible for cancellation. Check its schedule, payment, refund, and change requests.";
                return ReturnToBooking();
            }

            var occupied = await BookingSchedulePolicy.ScheduleOccupancy(_context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking())
                .Where(b => b.Id != booking.Id && b.EventDate.Date == booking.EventDate.Date).ToListAsync();
            var routeError = BookingSchedulePolicy.RemovalTravelError(booking, occupied, _venueDistanceService);
            if (routeError != null)
            {
                TempData["Error"] = routeError;
                return ReturnToBooking();
            }

            var staff = await _userManager.GetUsersInRoleAsync("Staff");
            var owners = await _userManager.GetUsersInRoleAsync("Owner");
            var cancelledAtUtc = DateTime.UtcNow;
            if (!BookingCancellationPolicy.IsOwnerCandidate(booking, TimeZoneInfo.ConvertTimeFromUtc(cancelledAtUtc, FeedbackPolicy.BusinessZone)))
            {
                TempData["Error"] = "This event has already started. Refresh the booking to see its current status.";
                return ReturnToBooking();
            }

            var code = $"BK-{booking.CreatedAt.Year}-{booking.Id:D3}";
            var previousStatus = booking.Status;
            var requiresFinancialReview = booking.Payments.Any(p => p.Status == PaymentStatus.Verified);
            booking.Status = BookingStatus.Cancelled;
            booking.CancelledAtUtc = cancelledAtUtc;
            booking.CancelledByUserId = actorId;
            booking.CancellationActorRole = actorRole;
            booking.CancellationReason = reason;
            booking.CancellationSource = source;
            booking.CancellationPreviousStatus = previousStatus;
            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = id, EventType = TimelineEventType.BookingCancelled, CreatedAt = cancelledAtUtc,
                Notes = $"Cancelled by {actorRole}." + (requiresFinancialReview ? " Verified payments retained. Financial review required." : "")
            });

            var detailLink = Url.Action(nameof(Details), "Bookings", new { id });
            var clientId = booking.ApplicationUserId;
            if (!string.IsNullOrWhiteSpace(clientId))
                _context.Notifications.Add(new Notification
                {
                    UserId = clientId, Title = "Booking cancelled", CreatedAt = cancelledAtUtc, Link = detailLink,
                    Message = $"A {actorRole} user cancelled booking {code}."
                        + (requiresFinancialReview ? " A financial review is required. Any refund is handled separately. Contact Staff for help." : "")
                });
            foreach (var user in staff.Concat(owners).Where(user => user.IsActive && user.Id != clientId && user.Id != actorId).DistinctBy(user => user.Id))
                _context.Notifications.Add(new Notification
                {
                    UserId = user.Id, Title = "Confirmed booking cancelled", CreatedAt = cancelledAtUtc, Link = detailLink,
                    Message = $"A {actorRole} user cancelled booking {code}. It was removed from confirmed reservations."
                });

            await _activityService.LogAsync(SystemActivityType.BookingCancelled, $"{actorRole} cancelled booking {code}.",
                actorId, User.Identity?.Name, id.ToString(), "Booking",
                new { BookingId = id, PreviousStatus = previousStatus, NewStatus = booking.Status, Reason = reason,
                    Source = booking.CancellationSource, AtUtc = cancelledAtUtc, FinancialReviewRequired = requiresFinancialReview });
            await transaction.CommitAsync();

            var confirmation = requiresFinancialReview
                ? $"Booking {code} was cancelled. Review its verified payments separately. No refund was approved or issued."
                : $"Booking {code} was cancelled.";
            TempData["Success"] = string.IsNullOrWhiteSpace(clientId)
                ? confirmation + " No Client account is linked. Contact the Client directly."
                : confirmation;
            return ReturnToBooking();
        }

        private static readonly string[] ClientCancellableStatuses =
        {
            BookingStatus.Pending,
            BookingStatus.AwaitingDownpayment,
            BookingStatus.AwaitingVerification,
            BookingStatus.Confirmed
        };

        [Authorize(Roles = "Client")]
        [HttpGet]
        public async Task<IActionResult> Cancel(int? id)
        {
            if (id == null) return NotFound();

            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var booking = await _context.Bookings
                .Include(b => b.Client)
                .Include(b => b.Service)
                .Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == id && b.ApplicationUserId == appUserId);

            if (booking == null) return NotFound();

            var verifiedInitial = booking.Payments.Where(p => p.Status == PaymentStatus.Verified && p.InitialVerificationAtUtc.HasValue)
                .OrderBy(p => p.InitialVerificationAtUtc).FirstOrDefault();
            if (await PaymentCompetitionMutationGuard.HasUnallocatedClaimForDisplayAsync(_context, booking.Id, HttpContext.RequestAborted))
            {
                TempData["Error"] = "A payment claim is still being reviewed. Contact Staff before requesting cancellation.";
                return RedirectToAction(nameof(MyBookings));
            }
            if (await BookingCancellationPolicy.HasOwnerCancellationConflictAsync(_context, booking.Id)
                || !BookingCancellationPolicy.IsClientDirectCancellationAllowed(booking, verifiedInitial, DateTime.UtcNow))
            {
                TempData["Error"] = verifiedInitial == null
                    ? "Direct cancellation is available only after the Owner verifies the initial payment. Contact Staff to request help."
                    : "Your 24-hour cancellation window has ended. Contact Staff to request a review.";
                return RedirectToAction(nameof(MyBookings));
            }

            ViewBag.CancellationDeadline = verifiedInitial!.InitialVerificationAtUtc!.Value.AddHours(24);
            return View(booking);
        }

        [HttpPost, ActionName("Cancel")]
        [Authorize(Roles = "Client")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CancelConfirmed(int id)
        {
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var snapshot = await _context.Bookings.AsNoTracking()
                .Where(b => b.Id == id && b.ApplicationUserId == appUserId)
                .Select(b => new { b.EventDate, b.StartTime, b.EndTime }).SingleOrDefaultAsync();
            if (snapshot == null) return NotFound();
            var slot = new Booking { EventDate = snapshot.EventDate, StartTime = snapshot.StartTime, EndTime = snapshot.EndTime };
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var scheduleLock = HttpContext.RequestServices.GetRequiredService<IScheduleApplicationLock>();
            foreach (var date in BookingSchedulePolicy.LockDates(slot).Distinct().OrderBy(d => d))
            {
                var acquired = await scheduleLock.AcquireAsync(date, HttpContext.RequestAborted);
                if (!acquired.Acquired)
                {
                    TempData["Error"] = acquired.ErrorMessage ?? "Schedule is being updated. Please try again.";
                    return RedirectToAction(nameof(MyBookings));
                }
            }
            var booking = await _context.Bookings.Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == id && b.ApplicationUserId == appUserId);

            if (booking == null) return NotFound();
            if (booking.EventDate != snapshot.EventDate || booking.StartTime != snapshot.StartTime || booking.EndTime != snapshot.EndTime)
            {
                TempData["Error"] = "The booking schedule changed. Refresh and try again.";
                return RedirectToAction(nameof(MyBookings));
            }

            var verifiedInitial = booking.Payments.Where(p => p.Status == PaymentStatus.Verified && p.InitialVerificationAtUtc.HasValue)
                .OrderBy(p => p.InitialVerificationAtUtc).FirstOrDefault();
            if (await PaymentCompetitionMutationGuard.HasUnallocatedClaimAsync(_context, booking.Id, HttpContext.RequestAborted))
            {
                TempData["Error"] = "A payment claim is still being reviewed. Contact Staff before requesting cancellation.";
                return RedirectToAction(nameof(MyBookings));
            }
            var hasConflict = await BookingCancellationPolicy.HasOwnerCancellationConflictAsync(_context, booking.Id);
            var occupied = await BookingSchedulePolicy.ScheduleOccupancy(_context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking())
                .Where(b => b.Id != booking.Id && b.EventDate.Date == booking.EventDate.Date).ToListAsync();
            var routeError = BookingSchedulePolicy.RemovalTravelError(booking, occupied, _venueDistanceService);
            var cancelledAtUtc = DateTime.UtcNow;
            if (hasConflict || routeError != null
                || !BookingCancellationPolicy.IsClientDirectCancellationAllowed(booking, verifiedInitial, cancelledAtUtc))
            {
                TempData["Error"] = routeError ?? "This booking is outside the direct cancellation window or is no longer eligible. Contact Staff if you need a cancellation review.";
                return RedirectToAction(nameof(MyBookings));
            }

            var previousStatus = booking.Status;
            booking.CancelledAtUtc = cancelledAtUtc;
            booking.CancelledByUserId = appUserId;
            booking.CancellationActorRole = "Client";
            booking.CancellationReason = "Client direct cancellation within 24 hours of initial payment verification.";
            booking.CancellationSource = BookingCancellationPolicy.ClientCancellationSource;
            booking.CancellationPreviousStatus = previousStatus;
            booking.CancellationPaymentId = verifiedInitial!.Id;
            booking.RefundEligible = true;
            booking.RefundEligibilityReason = "ClientCancellationWithin24Hours";
            booking.RefundEligibilityPaymentId = verifiedInitial.Id;
            booking.Status = BookingStatus.Cancelled;

            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.BookingCancelled,
                Notes = "Booking was cancelled by the client within the verified initial-payment cancellation window.",
                CreatedAt = DateTime.UtcNow
            });

            var staffUsers = await _userManager.GetUsersInRoleAsync("Staff");
            var ownerUsers = await _userManager.GetUsersInRoleAsync("Owner");

            foreach (var recipient in staffUsers.Concat(ownerUsers).Where(x=>x.IsActive).DistinctBy(x=>x.Id))
            {
                _context.Notifications.Add(new Notification
                {
                    UserId = recipient.Id,
                    Title = "Booking Cancelled",
                    Message = $"A client cancelled their booking for {booking.EventDate:MMMM dd, yyyy}.",
                    Link = $"/Bookings/Details/{booking.Id}",
                    IsRead = false,
                    CreatedAt = DateTime.UtcNow
                });
            }

            await _context.SaveChangesAsync();
            await _activityService.LogAsync(SystemActivityType.BookingCancelled,
                $"Booking #{booking.Id} cancelled by Client.", appUserId!, User.Identity?.Name,
                booking.Id.ToString(), "Booking", new { BookingId = booking.Id, ClientId = appUserId, ActorRole = "Client", Reason = booking.CancellationReason,
                    PreviousStatus = previousStatus, NewStatus = booking.Status, AtUtc = booking.CancelledAtUtc,
                    PaymentId = verifiedInitial.Id, RefundEligible = true, RefundEligibilityReason = booking.RefundEligibilityReason });
            await transaction.CommitAsync();

            TempData["Success"] = "Your booking was cancelled successfully.";
            return RedirectToAction(nameof(PaymentsController.RequestRefund), "Payments", new { bookingId = booking.Id });
        }

        [HttpPost]
        [Authorize(Roles = "Staff")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CancelAfterReview(int id, string? reason)
        {
            reason = reason?.Trim();
            if (string.IsNullOrWhiteSpace(reason) || reason.Length < 8 || reason.Length > 1000)
            {
                TempData["Error"] = "Record a cancellation reason of at least 8 characters.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var snapshot = await _context.Bookings.AsNoTracking().Where(b => b.Id == id)
                .Select(b => new { b.EventDate, b.StartTime, b.EndTime }).SingleOrDefaultAsync();
            if (snapshot == null) return NotFound();
            var slot = new Booking { EventDate = snapshot.EventDate, StartTime = snapshot.StartTime, EndTime = snapshot.EndTime };
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var scheduleLock = HttpContext.RequestServices.GetRequiredService<IScheduleApplicationLock>();
            foreach (var date in BookingSchedulePolicy.LockDates(slot).Distinct().OrderBy(d => d))
            {
                var acquired = await scheduleLock.AcquireAsync(date, HttpContext.RequestAborted);
                if (!acquired.Acquired)
                {
                    TempData["Error"] = acquired.ErrorMessage ?? "Schedule is being updated. Please try again.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }
            var booking = await _context.Bookings.Include(b => b.Payments).FirstOrDefaultAsync(b => b.Id == id);
            if (booking == null) return NotFound();
            if (booking.EventDate != snapshot.EventDate || booking.StartTime != snapshot.StartTime || booking.EndTime != snapshot.EndTime)
            {
                TempData["Error"] = "The booking schedule changed. Refresh and try again.";
                return RedirectToAction(nameof(Details), new { id });
            }
            var verifiedInitial = booking.Payments.Where(p => p.Status == PaymentStatus.Verified && p.InitialVerificationAtUtc.HasValue)
                .OrderBy(p => p.InitialVerificationAtUtc).FirstOrDefault();
            var linkedRequestExists = booking.CancellationRequestMessageId.HasValue
                && await _context.Messages.AnyAsync(m => m.Id == booking.CancellationRequestMessageId
                    && m.SenderId == booking.CancellationRequestByUserId
                    && m.Conversation != null &&
                    ((m.Conversation.BookingId == booking.Id && m.Conversation.ConversationType == ConversationTypes.Booking)
                     || (m.RelatedBookingId == booking.Id &&
                         m.Conversation.ConversationType == ConversationTypes.ClientSupport &&
                         m.Conversation.SupportClientId == booking.ApplicationUserId)));
            if (await PaymentCompetitionMutationGuard.HasUnallocatedClaimAsync(_context, booking.Id, HttpContext.RequestAborted)
                || !ClientCancellableStatuses.Contains(booking.Status) || booking.RefundEligible
                || booking.Payments.Any(p => p.Status is PaymentStatus.Pending or PaymentStatus.AdditionalEvidenceRequired)
                || verifiedInitial == null || booking.Status is BookingStatus.Cancelled or BookingStatus.Completed
                || !linkedRequestExists
                || DateTime.UtcNow < verifiedInitial.InitialVerificationAtUtc!.Value.AddHours(24))
            {
                TempData["Error"] = "This booking is not eligible for Staff cancellation review.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            var previousStatus = booking.Status;
            booking.Status = BookingStatus.Cancelled;
            booking.CancelledAtUtc = DateTime.UtcNow;
            booking.CancelledByUserId = actor;
            booking.CancellationActorRole = "Staff";
            booking.CancellationReason = reason;
            booking.CancellationSource = BookingCancellationPolicy.StaffReviewCancellationSource;
            booking.CancellationPreviousStatus = previousStatus;
            booking.CancellationPaymentId = verifiedInitial.Id;
            booking.RefundEligible = true;
            booking.RefundEligibilityReason = "StaffApprovedCancellation";
            booking.RefundEligibilityPaymentId = verifiedInitial.Id;
            _context.BookingTimelines.Add(new BookingTimeline { BookingId = booking.Id, EventType = TimelineEventType.BookingCancelled,
                Notes = "Staff-approved client cancellation: " + reason, CreatedAt = DateTime.UtcNow });
            await _context.SaveChangesAsync();
            if (!string.IsNullOrWhiteSpace(booking.ApplicationUserId))
            {
                _context.Notifications.Add(new Notification
                {
                    UserId = booking.ApplicationUserId,
                    Title = "Cancellation Approved for Refund Review",
                    Message = "Staff recorded your cancellation request. The Owner must still review any refund; no refund has been approved or paid.",
                    Link = "/Payments/MyRefundRequests",
                    IsRead = false,
                    CreatedAt = DateTime.UtcNow
                });
                await _context.SaveChangesAsync();
            }
            await _activityService.LogAsync(SystemActivityType.BookingCancelled, $"Booking #{booking.Id} cancelled by Staff after client request.",
                actor, User.Identity?.Name, booking.Id.ToString(), "Booking", new { BookingId = booking.Id, ClientId = booking.ApplicationUserId,
                    ActorRole = "Staff", Reason = reason, PreviousStatus = previousStatus, NewStatus = booking.Status,
                    AtUtc = booking.CancelledAtUtc, PaymentId = verifiedInitial.Id,
                    CancellationRequestMessageId = booking.CancellationRequestMessageId, ClientRequestReason = booking.CancellationRequestReason, RefundEligible = true,
                    RefundEligibilityReason = booking.RefundEligibilityReason });
            await transaction.CommitAsync();
            TempData["Success"] = "The cancellation was recorded and is eligible for Owner refund review. No refund was approved or paid.";
            return RedirectToAction(nameof(Details), new { id });
        }

        private void SetCreateStepOneViewBags()
        {
            ViewBag.EventTypes = BookingEventDetailsPolicy.EventTypes.ToList();
        }

        private void ValidateEventSpecificFields(BookingStepOneViewModel model)
        {
            var normalized = BookingEventDetailsPolicy.ValidateAndNormalize(
                model.EventType, model.Motif, model.PartyTheme, model.CelebrantName, model.Age, ModelState);
            model.Motif = normalized.Motif;
            model.PartyTheme = normalized.Theme;
            model.CelebrantName = normalized.Celebrant;
            model.Age = normalized.Age;
        }

        private void ValidateEventSpecificFields(BookingStepTwoViewModel model)
        {
            var normalized = BookingEventDetailsPolicy.ValidateAndNormalize(
                model.EventType, model.Motif, model.PartyTheme, model.CelebrantName, model.Age, ModelState);
            model.Motif = normalized.Motif;
            model.PartyTheme = normalized.Theme;
            model.CelebrantName = normalized.Celebrant;
            model.Age = normalized.Age;
        }

        private async Task<VenueDistanceResult> CalculateVenueServiceabilityAsync(
            DateTime eventDate,
            TimeSpan startTime,
            double venueLatitude,
            double venueLongitude)
        {
            // The official travel quote is always measured from the configured Aries Magic base.
            // A preceding reserved booking is used only for schedule feasibility, never for pricing.
            var baseQuote = _venueDistanceService.Calculate(venueLatitude, venueLongitude);
            if (!baseQuote.IsServiceable)
                return baseQuote;

            var requestedStart = eventDate.Date.Add(startTime);
            var previousBooking = await BookingSchedulePolicy.PreviousReservations(
                ScheduleOccupancy(), eventDate, requestedStart).FirstOrDefaultAsync();

            if (previousBooking == null)
                return baseQuote;

            var availableTravelTimeMinutes = Math.Max(0,
                (int)Math.Floor((requestedStart - previousBooking.EndTime).TotalMinutes));

            if (previousBooking.VenueLatitude is not double originLatitude
                || previousBooking.VenueLongitude is not double originLongitude
                || !VenueLocationPolicy.HasCoordinatePair(originLatitude, originLongitude)
                || !VenueLocationPolicy.InPhilippines(originLatitude, originLongitude))
            {
                const string reason = "The preceding reserved booking has no verified venue location, so travel time cannot be confirmed. Please select another time.";
                return new VenueDistanceResult
                {
                    DistanceKm = baseQuote.DistanceKm,
                    TravelFee = baseQuote.TravelFee,
                    ServiceZone = baseQuote.ServiceZone,
                    IsServiceable = false,
                    RequiresManualReview = false,
                    MaximumServiceDistanceKm = baseQuote.MaximumServiceDistanceKm,
                    EstimatedTravelTimeMinutes = baseQuote.EstimatedTravelTimeMinutes,
                    AvailableTravelTimeMinutes = availableTravelTimeMinutes,
                    UsesPreviousEventLocation = true,
                    HasSufficientTravelTime = false,
                    ServiceabilityReason = reason,
                    ScheduleTravelReason = reason,
                    OriginLatitude = baseQuote.OriginLatitude,
                    OriginLongitude = baseQuote.OriginLongitude,
                    StartingPointName = baseQuote.StartingPointName
                };
            }

            var scheduleRoute = _venueDistanceService.Calculate(
                originLatitude, originLongitude, venueLatitude, venueLongitude);
            var hasSufficientTravelTime = scheduleRoute.EstimatedTravelTimeMinutes <= availableTravelTimeMinutes;
            var scheduleReason = hasSufficientTravelTime
                ? null
                : "There is not enough travel time from the preceding reserved booking to the selected start time. Please select another time or venue.";

            return new VenueDistanceResult
            {
                // Pricing fields remain the office-to-venue quote.
                DistanceKm = baseQuote.DistanceKm,
                TravelFee = baseQuote.TravelFee,
                ServiceZone = baseQuote.ServiceZone,
                IsServiceable = baseQuote.IsServiceable && hasSufficientTravelTime,
                RequiresManualReview = baseQuote.RequiresManualReview && hasSufficientTravelTime,
                MaximumServiceDistanceKm = baseQuote.MaximumServiceDistanceKm,
                EstimatedTravelTimeMinutes = baseQuote.EstimatedTravelTimeMinutes,
                ScheduleTravelTimeMinutes = scheduleRoute.EstimatedTravelTimeMinutes,
                AvailableTravelTimeMinutes = availableTravelTimeMinutes,
                UsesPreviousEventLocation = true,
                HasSufficientTravelTime = hasSufficientTravelTime,
                ServiceabilityReason = scheduleReason ?? baseQuote.ServiceabilityReason,
                ScheduleTravelReason = scheduleReason,
                OriginLatitude = baseQuote.OriginLatitude,
                OriginLongitude = baseQuote.OriginLongitude,
                StartingPointName = baseQuote.StartingPointName
            };
        }
        private static string GetVenueServiceabilityError(VenueDistanceResult distance)
        {
            return distance.ServiceabilityReason
                   ?? $"This venue is outside the maximum service distance of {distance.MaximumServiceDistanceKm:0.##} KM. Please select another venue or contact Aries Magic for assistance.";
        }

        private IQueryable<Booking> PaymentLockedBookings() =>
            BookingSchedulePolicy.PaymentLockedBookings(_context.Payments.AsNoTracking());

        private IQueryable<Booking> ScheduleOccupancy() =>
            BookingSchedulePolicy.ScheduleOccupancy(
                _context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking());

        private static bool OverlapsWithBuffer(DateTime start, DateTime end, DateTime existingStart, DateTime existingEnd) =>
            BookingSchedulePolicy.OverlapsWithBuffer(start, end, existingStart, existingEnd);

        private async Task<bool> HasBookingConflict(DateTime requestedStart, DateTime requestedEnd, int? ignoreBookingId = null)
        {
            return await BookingSchedulePolicy.Conflicts(ScheduleOccupancy(), ignoreBookingId, requestedStart, requestedEnd).AnyAsync();
        }

        private async Task<bool> HasReachedDailyConfirmedLimit(DateTime eventDate)
        {
            var maxPerDay = await DateBookingCapacity.EffectiveLimitAsync(_context, eventDate);

            var confirmedCount = await _context.Bookings
                .CountAsync(b => b.Status == BookingStatus.Confirmed
                            && b.EventDate.Date == eventDate.Date);

            return confirmedCount >= maxPerDay;
        }

        private async Task<List<string>> GetUnavailableBookingDatesAsync()
        {
            var blockedDates = await _context.BlockedDates
                .Select(x => x.Date.Date)
                .ToListAsync();

            var defaultMax = BookingRules.MaximumDailyBookings;
            var dateOverrides = DateBookingCapacity.Overrides(await _context.DateBookingLimits.AsNoTracking().ToListAsync());

            var confirmedCounts = await _context.Bookings
                .Where(b => b.Status == BookingStatus.Confirmed)
                .GroupBy(b => b.EventDate.Date)
                .Select(g => new
                {
                    Date = g.Key,
                    Count = g.Count()
                })
                .ToListAsync();

            var fullDates = confirmedCounts
                .Where(x =>
                {
                    var limit = dateOverrides.GetValueOrDefault(x.Date.Date, defaultMax);
                    return x.Count >= limit;
                })
                .Select(x => x.Date)
                .ToList();

            return blockedDates
                .Union(fullDates)
                .Select(d => d.ToString("yyyy-MM-dd"))
                .ToList();
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        public async Task<IActionResult> CheckDateAvailability(DateTime date)
        {
            var blockedEntry = await _context.BlockedDates
                .FirstOrDefaultAsync(x => x.Date.Date == date.Date);

            var isBlocked = blockedEntry != null;
            var blockReason = blockedEntry?.Reason;

            var maxPerDay = await DateBookingCapacity.EffectiveLimitAsync(_context, date);

            var confirmedCount = await _context.Bookings
                .CountAsync(b => b.Status == BookingStatus.Confirmed && b.EventDate.Date == date.Date);

            var remainingSlots = Math.Max(0, maxPerDay - confirmedCount);

            return Json(new
            {
                isBlocked,
                blockReason,
                maxPerDay,
                confirmedCount,
                remainingSlots,
                isFull = confirmedCount >= maxPerDay
            });
        }

        [Authorize(Roles = "Client")]
        [HttpGet]
        public async Task<IActionResult> GetUnavailableTimeRanges(DateTime date)
        {
            var confirmedBookings = await _context.Bookings
                .Where(b => b.Status == BookingStatus.Confirmed && b.EventDate.Date == date.Date)
                .OrderBy(b => b.StartTime)
                .ToListAsync();

            var ranges = confirmedBookings.Select(b => new
            {
                start = b.StartTime.ToString("HH:mm"),
                end = b.EndTime.AddHours(1).ToString("HH:mm"),
                display = $"{b.StartTime:hh:mm tt} - {b.EndTime.AddHours(1):hh:mm tt}"
            }).ToList();

            return Json(ranges);
        }
    }
}
