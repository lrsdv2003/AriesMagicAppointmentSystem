using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Data;

namespace AriesMagicAppointmentSystem.Services
{
    public interface IBookingExpirationService
    {
        Task<int> ExpireOverdueBookingsAsync();
    }

    /// <summary>
    /// New approvals have a 24-hour initial proof window, anchored by an immutable UTC timeline event.
    /// Existing bookings without that event are left alone rather than assigned a fabricated deadline.
    /// Pending/verified proof submitted on time prevents expiry while Owner review is in progress.
    /// </summary>
    public class BookingExpirationService : IBookingExpirationService
    {
        private readonly ApplicationDbContext _context;
        private readonly ISystemActivityService _activityService;
        private readonly ILogger<BookingExpirationService> _logger;
        private readonly IScheduleApplicationLock _scheduleLock;

        public BookingExpirationService(
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            ISystemActivityService activityService,
            ILogger<BookingExpirationService> logger,
            IScheduleApplicationLock? scheduleLock = null)
        {
            _context = context;
            _activityService = activityService;
            _logger = logger;
            _scheduleLock = scheduleLock ?? new SqlServerScheduleApplicationLock(context);
        }

        public async Task<int> ExpireOverdueBookingsAsync()
        {
            var currentUtc = DateTime.UtcNow;
            // Capture the lock footprint without holding SQL row locks while waiting for the
            // mutex. The booking and payment evidence are rechecked inside the transaction.
            var candidates = await _context.Bookings.AsNoTracking()
                .Where(b => b.Status == BookingStatus.AwaitingDownpayment && b.ArchivedAt == null)
                .Where(b => _context.BookingTimelines.Any(t =>
                    t.BookingId == b.Id && t.EventType == TimelineEventType.PaymentWindowOpened
                    && t.CreatedAt <= currentUtc.AddHours(-24)))
                .Select(b => new { b.Id, b.EventDate, b.StartTime, b.EndTime }).ToListAsync();

            var count = 0;
            foreach (var candidate in candidates)
            {
                var id = candidate.Id;
                var slot = new Booking { EventDate = candidate.EventDate, StartTime = candidate.StartTime, EndTime = candidate.EndTime };
                await using var transaction =
                    await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                var acquired = true;
                foreach (var date in BookingSchedulePolicy.LockDates(slot).Distinct().OrderBy(d => d))
                {
                    if (!(await _scheduleLock.AcquireAsync(date)).Acquired)
                    {
                        acquired = false;
                        break;
                    }
                }
                if (!acquired)
                {
                    await transaction.RollbackAsync();
                    _logger.LogWarning("Schedule lock was unavailable while checking expiration for booking {BookingId}", id);
                    continue;
                }
                var booking = await _context.Bookings.FirstOrDefaultAsync(b => b.Id == id);
                if (booking != null) await _context.Entry(booking).ReloadAsync();

                if (booking == null || _context.Entry(booking).State == EntityState.Detached
                    || booking.EventDate != candidate.EventDate
                    || booking.StartTime != candidate.StartTime || booking.EndTime != candidate.EndTime
                    || booking.Status != BookingStatus.AwaitingDownpayment
                    || booking.ArchivedAt != null)
                {
                    await transaction.RollbackAsync();
                    continue;
                }

                var deadlineUtc = await InitialPaymentWindowPolicy.GetDeadlineUtcAsync(_context, id);
                if (!InitialPaymentWindowPolicy.IsOverdue(deadlineUtc, DateTime.UtcNow))
                {
                    await transaction.RollbackAsync();
                    continue;
                }

                // A successful in-window submission remains protected while Owner review is pending.
                // Additional-evidence requests likewise retain the original proof record for review.
                // With no pending or verified payment, AwaitingDownpayment is not a schedule
                // occupant before or after expiration; no neighboring route link is changed.
                if (await _context.Payments.AsNoTracking().AnyAsync(p => p.BookingId == id
                    && (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Verified
                        || p.Status == PaymentStatus.AdditionalEvidenceRequired)))
                {
                    await transaction.RollbackAsync();
                    continue;
                }

                if (await _context.BookingTimelines.AnyAsync(t =>
                    t.BookingId == id && t.EventType == TimelineEventType.BookingExpired))
                {
                    await transaction.RollbackAsync();
                    continue;
                }

                var nowUtc = DateTime.UtcNow;
                booking.Status = BookingStatus.Expired;
                booking.TrashReason = TrashReason.BookingRequestExpired;
                booking.TrashNotes = "No qualifying initial payment proof was submitted within 24 hours of Staff approval.";
                booking.ArchivedAt = nowUtc;
                _context.BookingTimelines.Add(new BookingTimeline
                {
                    BookingId = id,
                    EventType = TimelineEventType.BookingExpired,
                    Notes = $"24-hour Staff-approval payment window elapsed at {deadlineUtc:O}. "
                          + "No qualifying payment proof remained under review or verified.",
                    CreatedAt = nowUtc
                });

                if (!string.IsNullOrWhiteSpace(booking.ApplicationUserId))
                {
                    _context.Notifications.Add(new Notification
                    {
                        UserId = booking.ApplicationUserId,
                        Title = "Booking Expired",
                        Message = $"Booking BK-{booking.CreatedAt.Year}-{id:D3} expired because no qualifying payment proof was submitted before "
                                  + InitialPaymentWindowPolicy.FormatManila(deadlineUtc!.Value)
                                  + ". Please contact Staff if you need assistance.",
                        Link = $"/Bookings/Details/{id}",
                        IsRead = false,
                        CreatedAt = DateTime.Now
                    });
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                count++;

                try
                {
                    await _activityService.LogAsync(
                        SystemActivityType.BookingExpired,
                        $"Booking BK-{booking.CreatedAt.Year}-{id:D3} expired after the 24-hour initial proof window.",
                        "SYSTEM", "System (Payment Deadline)", id.ToString(), "Booking",
                        new { BookingId = id, DeadlineUtc = deadlineUtc, ExpiredAtUtc = nowUtc });
                }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "Unable to write additional audit activity for expired booking {BookingId}", id);
                }
                _logger.LogInformation("Expired unpaid booking {BookingId} at {DeadlineUtc}", id, deadlineUtc);
            }
            return count;
        }
    }
}
