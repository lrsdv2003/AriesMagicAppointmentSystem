using System.Security.Claims;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using AriesMagicAppointmentSystem.ViewModels;
using AriesMagicAppointmentSystem.ViewComponents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AriesMagicAppointmentSystem.Controllers
{
    [RequestSizeLimit(5 * 1024 * 1024 + 65536)]
    public class PaymentsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IWebHostEnvironment _environment;
        private readonly IEmailService _emailService;
        private readonly EmailOutbox _emailOutbox;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ContractPdfService _contractPdfService;
        private readonly IOcrVerificationService _ocrService;
        private readonly ISystemActivityService _activityService;
        private readonly IConfiguration _configuration;
        private readonly IPaymentFinancialService _financialService;
        private readonly IScheduleApplicationLock _scheduleApplicationLock;
        private readonly IVenueDistanceService _venueDistanceService;
        private const decimal FixedDownpaymentAmount = 2000m;

        // Admission, scheduling, finalization and refund handling are not integrated yet.
        // Configuration alone must not turn on this partial implementation.
        private static bool PaymentPriorityIntegrationReady() => false;
        private bool PaymentPriorityEnabled => PaymentPriorityIntegrationReady()
            && _configuration.GetValue<bool>("PaymentPriority:Enabled");

        private const long MaxProofImageSize = 5 * 1024 * 1024; // 5MB

        private static readonly string[] AllowedExtensions =
        {
            ".jpg", ".jpeg", ".png", ".webp"
        };
        private static readonly string[] AllowedContentTypes =
        {
            "image/jpeg",
            "image/png",
            "image/webp"
        };

        public PaymentsController(
            ApplicationDbContext context,
            IWebHostEnvironment environment,
            IEmailService emailService,
            UserManager<ApplicationUser> userManager,
            ContractPdfService contractPdfService,
            IOcrVerificationService ocrService,
            ISystemActivityService activityService,
            IConfiguration configuration,
            IPaymentFinancialService financialService,
            IScheduleApplicationLock scheduleApplicationLock,
            IVenueDistanceService venueDistanceService)
        {
            _context = context;
            _environment = environment;
            _emailService = emailService;
            _emailOutbox = new EmailOutbox(context);
            _userManager = userManager;
            _contractPdfService = contractPdfService;
            _ocrService = ocrService;
            _activityService = activityService;
            _configuration = configuration;
            _financialService = financialService;
            _scheduleApplicationLock = scheduleApplicationLock;
            _venueDistanceService = venueDistanceService;
        }

        public override async Task OnActionExecutionAsync(
            Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context,
            Microsoft.AspNetCore.Mvc.Filters.ActionExecutionDelegate next)
        {
            var result = await next();
            if (Request.Headers["X-Owner-Action"] != "true" || !HttpMethods.IsPost(Request.Method)) return;
            if (result.Exception != null && !result.ExceptionHandled)
            {
                HttpContext.RequestServices.GetRequiredService<ILogger<PaymentsController>>()
                    .LogError(result.Exception, "Owner financial action failed");
                result.ExceptionHandled = true;
                result.Result = StatusCode(DatabaseConflictFilter.IsConflict(result.Exception) ? 409 : 500,
                    new { error = "Unable to finish this action. Refresh to check the current status." });
            }
            else if (result.Result is RedirectToActionResult redirect)
            {
                result.Result = Json(new { redirectUrl = Url.Action(redirect.ActionName, redirect.ControllerName, redirect.RouteValues) });
            }
        }

        [Authorize(Roles = "Client")]
        public async Task<IActionResult> Upload(int? bookingId)
        {
            await HttpContext.RequestServices.GetRequiredService<IBookingExpirationService>()
                .ExpireOverdueBookingsAsync();
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var viewModel = new PaymentUploadViewModel
            {
                FixedDownpaymentAmount = FixedDownpaymentAmount,
                PaymentOption = "Minimum",
                GCashQrPath = "/images/gcash-qr.jpeg",
                Bookings = await GetPayableBookingsAsync(appUserId)
            };
            if (!bookingId.HasValue && viewModel.Bookings.Count > 0 && int.TryParse(viewModel.Bookings[0].Value, out var firstBooking))
                bookingId = firstBooking;

            if (bookingId.HasValue && viewModel.Bookings.Any(b => b.Value == bookingId.Value.ToString()))
            {
                viewModel.BookingId = bookingId.Value;
                var summary = await _financialService.GetSummaryAsync(bookingId.Value);
                viewModel.ExpectedLatestPaymentId = summary.Ledger.Select(p => p.PaymentId).DefaultIfEmpty(0).Max();
                viewModel.Options = PaymentOptions.Build(summary.BookingTotal, summary.TotalVerifiedPayments);
            }
            ViewBag.PaymentDeadlines = (await InitialPaymentWindowPolicy.GetDeadlinesUtcAsync(
                _context, viewModel.Bookings.Where(b => int.TryParse(b.Value, out _))
                    .Select(b => int.Parse(b.Value))))
                .ToDictionary(kv => kv.Key, kv => InitialPaymentWindowPolicy.FormatManila(kv.Value));
            return View(viewModel);
        }

        // This intentionally does not reject a payment, credit funds, or create a
        // refund. A claim can stop holding the competition only when an Owner has
        // completed the investigation and confirmed that no additional funds exist.
        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResolvePriorityInvestigation(int id, string? classification,
            string? reason, bool officialHistoryReviewed, bool noAdditionalFundsReceived,
            bool investigationComplete, int? duplicateOfPaymentId, string? confirmedReference)
        {
            // The priority lifecycle is deliberately unavailable until admission,
            // original proof retention, allocation and refund handling are complete.
            if (!PaymentPriorityEnabled) return NotFound();
            IActionResult ReviewError(string message)
            {
                TempData["Error"] = message;
                return RedirectToAction(nameof(Verify), new { id });
            }
            var ownerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(ownerId)) return Forbid();
            classification = classification?.Trim();
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var payment = await _context.Payments.Include(p => p.Booking).FirstOrDefaultAsync(p => p.Id == id);
            var claim = await _context.PaymentPriorityClaims.FirstOrDefaultAsync(c => c.PaymentId == id);
            if (payment?.Booking == null || claim == null) return NotFound();
            if (payment.Status != PaymentStatus.Pending || classification == null ||
                !PaymentClaimInvestigationPolicy.CanResolve(claim, classification, reason,
                    officialHistoryReviewed, noAdditionalFundsReceived, investigationComplete))
                return ReviewError("Complete the investigation and confirm that no additional funds were received. Otherwise leave the claim unresolved.");

            if (!await AcquirePaymentReferenceLockAsync(transaction) || !await LockAndReloadScheduleAsync(payment.Booking))
                return ReviewError("Payment review or the schedule is busy. Refresh and try again.");
            await _context.Entry(payment).ReloadAsync();
            await _context.Entry(claim).ReloadAsync();
            if (payment.Status != PaymentStatus.Pending ||
                !PaymentClaimInvestigationPolicy.CanResolve(claim, classification, reason,
                    officialHistoryReviewed, noAdditionalFundsReceived, investigationComplete))
                return ReviewError("This payment has changed. Refresh the review page.");

            string? duplicateReference = null;
            if (classification == PaymentClaimEligibility.Duplicate)
            {
                if (!duplicateOfPaymentId.HasValue || duplicateOfPaymentId.Value == payment.Id ||
                    string.IsNullOrWhiteSpace(confirmedReference) || confirmedReference.Trim().Length > 100)
                    return ReviewError("Enter the previously verified payment and its confirmed GCash reference.");
                var original = await _context.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == duplicateOfPaymentId.Value);
                var normalized = NormalizePriorityReference(confirmedReference.Trim());
                if (original == null || original.Status != PaymentStatus.Verified ||
                    !string.Equals(original.PaymentMethod, "GCash", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(original.TransactionReference) || normalized.Length == 0 ||
                    normalized != NormalizePriorityReference(original.TransactionReference))
                    return ReviewError("The duplicate must match an existing verified GCash payment reference.");
                duplicateReference = normalized;
            }

            claim.Eligibility = classification;
            claim.AllocationReason = reason!.Trim();
            claim.VerifiedAtUtc = DateTime.UtcNow;
            claim.VerifiedByUserId = ownerId;
            claim.VerificationSource = PaymentClaimInvestigationPolicy.ResolutionSource;
            claim.VerifiedReference = duplicateReference;
            await _context.SaveChangesAsync();
            await LogActivityAsync(SystemActivityType.PaymentClaimInvestigationResolved,
                $"Owner resolved payment claim #{id} as {classification} after investigation; no additional funds were recorded.",
                id.ToString(), "Payment", new { Classification = classification, Reason = claim.AllocationReason,
                    DuplicateOfPaymentId = duplicateOfPaymentId, OfficialHistoryReviewed = true,
                    NoAdditionalFundsReceived = true, InvestigationComplete = true });
            if (!string.IsNullOrWhiteSpace(payment.Booking.ApplicationUserId))
                await CreateNotificationAsync(payment.Booking.ApplicationUserId, "Payment review update",
                    "Your submitted receipt requires payment resolution. Please contact the team for assistance.", "/Payments/MyUploads");
            await transaction.CommitAsync();
            TempData["Success"] = "The investigation was recorded. No payment or refund was issued.";
            return RedirectToAction(nameof(Verify), new { id });
        }

        [HttpPost]
        [Authorize(Roles = "Client")]
        [ValidateAntiForgeryToken]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("uploads")]
        public async Task<IActionResult> Upload(PaymentUploadViewModel model)
        {
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            model.FixedDownpaymentAmount = FixedDownpaymentAmount;
            model.GCashQrPath = "/images/gcash-qr.jpeg";

            if (!ModelState.IsValid)
            {
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var booking = await _context.Bookings
                .Include(b => b.Service)
                .FirstOrDefaultAsync(b => b.Id == model.BookingId && b.ApplicationUserId == appUserId);

            if (booking == null || !(booking.Status == BookingStatus.AwaitingDownpayment || booking.Status == BookingStatus.Confirmed || booking.Status == BookingStatus.Completed))
            {
                ModelState.AddModelError("", "Selected booking is not eligible for a payment.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            if (!await LockAndReloadScheduleAsync(booking))
            {
                ModelState.AddModelError("", "The schedule changed or is being updated. Refresh and try again.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            if (!VenueLocationPolicy.CanOpenPayment(booking, _venueDistanceService))
            {
                ModelState.AddModelError("", "The venue must be verified and within the service area before submitting payment proof.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            var initialDeadlineUtc = await InitialPaymentWindowPolicy.GetDeadlineUtcAsync(_context, booking.Id);
            if (booking.Status == BookingStatus.AwaitingDownpayment
                && InitialPaymentWindowPolicy.IsOverdue(initialDeadlineUtc, DateTime.UtcNow))
            {
                ModelState.AddModelError("", "This booking's 24-hour payment-proof submission deadline has passed. Please view the expired booking or contact Staff.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            var financialBefore = await _financialService.GetSummaryAsync(booking.Id);
            model.Options = PaymentOptions.Build(financialBefore.BookingTotal, financialBefore.TotalVerifiedPayments);
            // A retried form remains the same intent even after the Owner has reviewed it.
            // Compare against persisted history inside the existing serializable transaction.
            var latestPaymentId = financialBefore.Ledger.Select(p => p.PaymentId).DefaultIfEmpty(0).Max();
            if (model.ExpectedLatestPaymentId != latestPaymentId)
            {
                ModelState.AddModelError("", "Payment activity has changed since this form was opened. Review the current payment activity and open a fresh form before submitting another installment.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }
            if (financialBefore.RemainingBalance <= 0)
            {
                ModelState.AddModelError("", "This booking is already fully paid.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }
            if (financialBefore.HasPendingVerification || financialBefore.HasAdditionalEvidenceRequired)
            {
                ModelState.AddModelError("", "A payment for this booking is already awaiting verification. Please wait for the current review to finish.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }
            if (financialBefore.TotalVerifiedPayments > 0m)
            {
                ModelState.AddModelError("", "The initial payment has already been verified. Further client payment-proof uploads are closed; the remaining balance is due on the event day.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }
            var selected = model.Options.SingleOrDefault(o => o.Key == model.PaymentOption);
            if (selected == null || model.Options.Count == 0)
            {
                ModelState.AddModelError(nameof(model.PaymentOption), "Choose a valid payment option for this booking.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }
            model.Amount = selected.Amount;
            if (model.Amount <= 0m || model.Amount > financialBefore.RemainingBalance)
            {
                ModelState.AddModelError(nameof(model.PaymentOption), "The selected initial payment must be positive and no greater than the booking balance.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            var paymentSubmittedAtUtc = DateTime.UtcNow;
            var requestedStart = booking.StartTime;
            var requestedEnd = booking.EndTime;
            var earlierSecuredBooking = financialBefore.TotalVerifiedPayments <= 0
                ? await FindEarlierSecuredSlotBookingAsync(booking, paymentSubmittedAtUtc)
                : null;
            var hasScheduleConflict = financialBefore.TotalVerifiedPayments <= 0 && await HasPaidScheduleConflict(
                booking.Id, requestedStart, requestedEnd);
            if (hasScheduleConflict && earlierSecuredBooking == null)
            {
                ModelState.AddModelError(
                    "",
                    "This schedule is no longer available because another client has already submitted payment for the same date and time.");

                model.Bookings = await GetPayableBookingsAsync(appUserId);

                return View(model);
            }
            if (earlierSecuredBooking == null && booking.Status != BookingStatus.Confirmed)
            {
                var routeError = await InsertionScheduleErrorAsync(booking);
                if (routeError != null)
                {
                    ModelState.AddModelError("", routeError);
                    model.Bookings = await GetPayableBookingsAsync(appUserId);
                    return View(model);
                }
            }
            if (model.ProofImage == null || model.ProofImage.Length == 0)
            {
                ModelState.AddModelError("", "Please upload a proof image.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            var fileValidationError = await ValidateProofImageAsync(model.ProofImage);

            if (!string.IsNullOrWhiteSpace(fileValidationError))
            {
                ModelState.AddModelError("", fileValidationError);
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            // Check again after file validation; the current SERIALIZABLE transaction protects
            // the booking/payment check against the scheduled expiration writer.
            if (booking.Status == BookingStatus.AwaitingDownpayment
                && InitialPaymentWindowPolicy.IsOverdue(initialDeadlineUtc, DateTime.UtcNow))
            {
                ModelState.AddModelError("", "The 24-hour payment-proof window closed while this form was being processed. The receipt was not recorded. Contact Staff for assistance.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }
            (string StoredPath, string PhysicalPath) savedProof;
            try
            {
                savedProof = await SavePrivateProofAsync(model.ProofImage, "payments");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HttpContext.RequestServices.GetRequiredService<ILogger<PaymentsController>>()
                    .LogError("Private payment proof storage failed. FailureClass={FailureClass}", ex.GetType().Name);
                ModelState.AddModelError("", "Your receipt could not be securely saved. No payment was submitted. Please retry or contact Staff.");
                model.Bookings = await GetPayableBookingsAsync(appUserId);
                return View(model);
            }

            // If a later SQL/audit step fails, remove this newly uploaded file. On an
            // ambiguous commit result, retain evidence for private-file reconciliation.
            var receiptCommitted = false;
            var commitAttempted = false;
            try
            {
            var payment = new Payment
            {
                BookingId = model.BookingId,
                Amount = model.Amount,
                ExpectedAmountAtUpload = model.Amount,
                ProofImagePath = savedProof.StoredPath,
                PaymentMethod = model.PaymentMethod.Trim(),
                Status = PaymentStatus.Pending,
                UploadedAt = DateTime.Now
            };

            _context.Payments.Add(payment);

            booking.RequiredDownpayment = FixedDownpaymentAmount;
            if (financialBefore.TotalVerifiedPayments <= 0 && booking.Status == BookingStatus.AwaitingDownpayment)
                booking.Status = BookingStatus.AwaitingVerification;
            if (model.Amount > financialBefore.RemainingBalance)
                payment.ReviewerNote = $"Payment amount exceeds the remaining balance of ₱{financialBefore.RemainingBalance:N2}. Manual review required.";

            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.DownpaymentUploaded,
                Notes = "Client uploaded payment proof.",
                CreatedAt = DateTime.Now
            });

            await _context.SaveChangesAsync();

            if (earlierSecuredBooking != null && financialBefore.TotalVerifiedPayments <= 0)
            {
                var previousBookingStatus=booking.Status;
                booking.Status=BookingStatus.Cancelled;
                booking.CancelledAtUtc=DateTime.UtcNow;
                booking.CancelledByUserId=appUserId;
                booking.CancellationActorRole="System";
                booking.CancellationReason="Payment was submitted after another Client had already secured the requested overlapping schedule.";
                booking.CancellationSource=BookingSchedulePolicy.EarlierPaymentSecuredSlotSource;
                booking.CancellationPreviousStatus=previousBookingStatus;
                booking.CancellationPaymentId=payment.Id;
                booking.RefundEligible=true;
                booking.RefundEligibilityReason="PaymentReceivedSlotUnavailable";
                booking.RefundEligibilityPaymentId=payment.Id;
                _context.BookingTimelines.Add(new BookingTimeline {BookingId=booking.Id,EventType=TimelineEventType.BookingCancelled,
                    Notes="Payment proof was received, but an earlier Owner-verified payment had secured the overlapping slot. The proof remains pending Owner verification for refund review.",CreatedAt=DateTime.UtcNow});
                await _context.SaveChangesAsync();
                await _activityService.LogAsync(SystemActivityType.BookingCancelled,$"Booking #{booking.Id} closed because an earlier verified payment secured the slot.",
                    appUserId!,User.Identity?.Name,booking.Id.ToString(),"Booking",new {BookingId=booking.Id,ClientId=appUserId,ActorRole="System",
                        Reason=booking.CancellationReason,PreviousStatus=previousBookingStatus,NewStatus=booking.Status,PaymentId=payment.Id,
                        ConflictingBookingId=earlierSecuredBooking.Id,RefundEligible=true,RefundEligibilityReason=booking.RefundEligibilityReason});
            }

            OcrVerification ocr;
            try
            {
                ocr = await AnalyzePaymentProofAsync(payment, savedProof.PhysicalPath, OcrVerificationPurposes.PaymentProof);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                HttpContext.RequestServices.GetRequiredService<ILogger<PaymentsController>>()
                    .LogWarning("Payment proof OCR boundary failed; requiring manual review. FailureClass={FailureClass}", ex.GetType().Name);
                ocr = new OcrVerification
                {
                    PaymentId = payment.Id,
                    VerificationPurpose = OcrVerificationPurposes.PaymentProof,
                    ProcessedAt = DateTime.UtcNow,
                    VerificationResult = OcrVerificationResults.OcrFailed,
                    ProcessingError = "OCR could not analyze this receipt. Owner manual review is required.",
                    WarningSummary = "OCR analysis was inconclusive. Verify the original private proof manually."
                };
            }
            _context.OcrVerifications.Add(ocr);
            payment.TransactionReference = ocr.ExtractedReferenceNumber;
            await _context.SaveChangesAsync();

            await LogActivityAsync(SystemActivityType.PaymentProofSubmitted, $"Payment proof submitted for booking #{booking.Id}.", payment.Id.ToString(), "Payment");
            await LogActivityAsync(SystemActivityType.OcrAnalysisCompleted, $"OCR analysis completed for payment #{payment.Id}: {ocr.VerificationResult}.", payment.Id.ToString(), "Payment", new { ocr.VerificationResult, ocr.OcrConfidence, ocr.IsDuplicateReference });
            if (financialBefore.TotalVerifiedPayments <= 0 && earlierSecuredBooking == null)
                await NotifyAffectedClientsAboutLockedScheduleAsync(booking);
            await NotifyInternalReviewersAsync("New Payment Verification Required", $"A payment proof was submitted for Booking #BK-{booking.Id}. OCR result: {ocr.VerificationResult}.", $"/Payments/Verify/{payment.Id}");
            commitAttempted = true;
            await transaction.CommitAsync();
            receiptCommitted = true;
            }
            finally
            {
                if (!receiptCommitted && !commitAttempted)
                {
                    try { System.IO.File.Delete(savedProof.PhysicalPath); }
                    catch (Exception ex)
                    {
                        HttpContext.RequestServices.GetRequiredService<ILogger<PaymentsController>>()
                            .LogWarning("Failed to clean up uncommitted proof. FailureClass={FailureClass}", ex.GetType().Name);
                    }
                }
            }

            TempData["Success"] = model.Amount > financialBefore.RemainingBalance
                ? $"Payment amount exceeds the remaining balance of ₱{financialBefore.RemainingBalance:N2}. Manual review required; the balance will not change unless an authorized reviewer resolves the discrepancy."
                : "Payment proof successfully submitted. Your payment is awaiting Owner verification. Your balance will update only after Owner approval.";
            return RedirectToAction(nameof(MyUploads));
        }

        [Authorize(Roles = "Client")]
        public async Task<IActionResult> MyUploads()
        {
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var payments = await _context.Payments
                .AsNoTracking()
                .Include(p => p.Booking)
                    .ThenInclude(b => b!.Client)
                .Include(p => p.Booking)
                    .ThenInclude(b => b!.Service)
                .Where(p => p.Booking != null && p.Booking.ApplicationUserId == appUserId)
                .OrderByDescending(p => p.UploadedAt)
                .ToListAsync();

            ViewBag.FinancialSummaries = await _financialService.GetSummariesAsync(payments.Select(p => p.BookingId));
            var payableOptions = await GetPayableBookingsAsync(appUserId);
            ViewBag.PayableBookingIds = payableOptions.Select(p => int.TryParse(p.Value, out var id) ? id : 0).ToHashSet();
            ViewBag.PayableBookingOptions = payableOptions;
            return View(payments);
        }

        [Authorize(Roles = "Client,Owner")]
        public async Task<IActionResult> PaymentProof(int id)
        {
            var payment = await _context.Payments.AsNoTracking().Include(p => p.Booking).FirstOrDefaultAsync(p => p.Id == id);
            if (payment == null) return NotFound();
            var uid = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var internalUser = User.IsInRole("Owner");
            if (!internalUser && (!User.IsInRole("Client") || payment.Booking?.ApplicationUserId != uid)) return Forbid();
            return ServeFinancialProof(payment.ProofImagePath);
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> ProofHistory(int id)
        {
            var payment = await _context.Payments.AsNoTracking().Include(p => p.Booking).Include(p => p.ProofRevisions)
                .FirstOrDefaultAsync(p => p.Id == id);
            return payment == null ? NotFound() : View(payment);
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> PaymentProofRevision(int id)
        {
            var revision = await _context.PaymentProofRevisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
            return revision == null ? NotFound() : ServeFinancialProof(revision.ProofImagePath);
        }

        [Authorize(Roles = "Client,Owner")]
        public async Task<IActionResult> RefundProof(int id, bool confirmation = false)
        {
            var refund = await _context.RefundRequests.AsNoTracking().Include(r => r.Booking).FirstOrDefaultAsync(r => r.Id == id);
            if (refund == null) return NotFound();
            var uid = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var internalUser = User.IsInRole("Owner");
            if (!internalUser && (!User.IsInRole("Client") || refund.Booking?.ApplicationUserId != uid)) return Forbid();
            var path = confirmation ? refund.RefundProofImagePath : refund.PaymentProofImagePath;
            if (string.IsNullOrWhiteSpace(path)) return NotFound();
            return ServeFinancialProof(path);
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RequestAdditionalEvidence(int id, string? reason)
        {
            if (reason?.Length > 1000) return BadRequest("Evidence instructions must be at most 1,000 characters.");
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var payment = await _context.Payments.Include(p => p.Booking).FirstOrDefaultAsync(p => p.Id == id);
            if (payment == null) return NotFound();
            if (payment.Status is PaymentStatus.Verified or PaymentStatus.Rejected)
                return RedirectToAction(nameof(Verify), new { id });
            if (payment.Booking == null || !await LockAndReloadScheduleAsync(payment.Booking))
            {
                TempData["Error"] = "The schedule changed or is being updated. Refresh and try again.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            await _context.Entry(payment).ReloadAsync();
            if (payment.Status is PaymentStatus.Verified or PaymentStatus.Rejected)
                return RedirectToAction(nameof(Verify), new { id });
            if (await _context.PaymentPriorityClaims.AsNoTracking().AnyAsync(c => c.PaymentId == id))
            {
                TempData["Error"] = "Priority payment evidence requires a separate review. Contact the administrator.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            if (payment.Status == PaymentStatus.Pending && await RemovalScheduleErrorAsync(payment) is string removalError)
            {
                TempData["Error"] = removalError;
                return RedirectToAction(nameof(Verify), new { id });
            }
            var previousStatus = payment.Status;
            payment.Status = PaymentStatus.AdditionalEvidenceRequired;
            payment.ReviewerNote = string.IsNullOrWhiteSpace(reason) ? "Please upload a clearer screenshot showing the full transaction details." : reason.Trim();
            payment.VerifiedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            payment.VerifiedByUserName = User.Identity?.Name;
            await _context.SaveChangesAsync();
            if (!string.IsNullOrWhiteSpace(payment.Booking?.ApplicationUserId))
                await CreateNotificationAsync(payment.Booking.ApplicationUserId, "Additional Payment Proof Required",
                    "Please upload a new receipt image for the same payment. Open Payments to view the Owner's instructions.",
                    $"/Payments/MyUploads#replace-proof-{payment.Id}");
            await LogActivityAsync(SystemActivityType.PaymentAdditionalEvidenceRequested, $"Owner requested additional evidence for payment #{id}.", id.ToString(), "Payment", new { PreviousStatus = previousStatus, NewStatus = payment.Status, OwnerUserId = payment.VerifiedByUserId, OwnerName = payment.VerifiedByUserName, ReviewNotes = payment.ReviewerNote });
            await transaction.CommitAsync();
            TempData["Success"] = "Client was asked to submit additional payment evidence.";
            return RedirectToAction(nameof(Verify), new { id });
        }

        [HttpPost]
        [Authorize(Roles = "Client")]
        [ValidateAntiForgeryToken]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("uploads")]
        public async Task<IActionResult> ReplaceProof(int id, IFormFile proofImage)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var uid = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var payment = await _context.Payments.Include(p => p.Booking).FirstOrDefaultAsync(p => p.Id == id && p.Booking != null && p.Booking.ApplicationUserId == uid);
            if (payment == null) return NotFound();
            if (payment.Status != PaymentStatus.AdditionalEvidenceRequired) return Forbid();
            if (payment.Booking == null || !await LockAndReloadScheduleAsync(payment.Booking))
            {
                TempData["Error"] = "The schedule changed or is being updated. Refresh and try again.";
                return RedirectToAction(nameof(MyUploads));
            }
            await _context.Entry(payment).ReloadAsync();
            if (payment.Status != PaymentStatus.AdditionalEvidenceRequired || payment.Booking.ApplicationUserId != uid) return Forbid();
            if (await _context.PaymentPriorityClaims.AsNoTracking().AnyAsync(c => c.PaymentId == id))
            {
                TempData["Error"] = "This receipt requires review. Please contact the team for assistance.";
                return RedirectToAction(nameof(MyUploads));
            }
            var refundException = payment.Booking.RefundEligible && payment.Booking.RefundEligibilityPaymentId == payment.Id
                && payment.Booking.RefundEligibilityReason == "PaymentReceivedSlotUnavailable";
            if (!refundException && !VenueLocationPolicy.CanOpenPayment(payment.Booking, _venueDistanceService))
            {
                TempData["Error"] = "The venue must be verified and within the service area before replacing payment proof.";
                return RedirectToAction(nameof(MyUploads));
            }
            if (!refundException && payment.Booking.Status != BookingStatus.Confirmed
                && await InsertionScheduleErrorAsync(payment.Booking) is string insertionError)
            {
                TempData["Error"] = insertionError;
                return RedirectToAction(nameof(MyUploads));
            }
            var validation = await ValidateProofImageAsync(proofImage);
            if (validation != null) { TempData["Error"] = validation; return RedirectToAction(nameof(MyUploads)); }
            var saved = await SavePrivateProofAsync(proofImage, "payments");
            _context.PaymentProofRevisions.Add(new PaymentProofRevision
            {
                PaymentId = payment.Id,
                ProofImagePath = payment.ProofImagePath,
                Amount = payment.Amount,
                PaymentMethod = payment.PaymentMethod,
                Status = payment.Status,
                UploadedAt = payment.UploadedAt,
                ReviewerNote = payment.ReviewerNote,
                ArchivedAtUtc = DateTime.UtcNow
            });
            payment.ProofImagePath = saved.StoredPath;
            payment.Status = PaymentStatus.Pending;
            payment.UploadedAt = DateTime.Now;
            payment.ReviewerNote = null;
            payment.TransactionReference = null;
            await _context.SaveChangesAsync();
            var ocr = await AnalyzePaymentProofAsync(payment, saved.PhysicalPath);
            _context.OcrVerifications.Add(ocr);
            payment.TransactionReference = ocr.ExtractedReferenceNumber;
            await _context.SaveChangesAsync();
            await NotifyInternalReviewersAsync("Updated Payment Proof Submitted", $"Replacement evidence for Booking #BK-{payment.BookingId}. OCR result: {ocr.VerificationResult}.", $"/Payments/Verify/{payment.Id}");
            await LogActivityAsync(SystemActivityType.PaymentProofSubmitted, $"Replacement payment proof submitted for payment #{id}.", id.ToString(), "Payment");
            await transaction.CommitAsync();
            TempData["Success"] = "Your new payment proof was submitted and is awaiting Owner verification.";
            return RedirectToAction(nameof(MyUploads));
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> PendingVerification(string filter = "awaiting", string? q = null, string? paymentMethod = null, DateTime? date = null, int page = 1, int pageSize = 5, string sortBy = "newest")
        {
            filter = filter?.ToLowerInvariant() is "verified" or "rejected" or "evidence" or "mismatch" or "ocrfailed" ? filter.ToLowerInvariant() : "awaiting";
            q = q?.Trim();
            sortBy = string.Equals(sortBy, "oldest", StringComparison.OrdinalIgnoreCase) ? "oldest" : "newest";
            ViewBag.SortBy = sortBy;
            var query = _context.Payments
                .AsNoTracking()
                .Include(p => p.Booking).ThenInclude(b => b!.Client)
                .Include(p => p.Booking).ThenInclude(b => b!.Service)
                .Include(p => p.OcrVerifications)
                .Include(p => p.ProofRevisions)
                .AsQueryable();

            query = filter.ToLowerInvariant() switch
            {
                "verified" => query.Where(p => p.Status == PaymentStatus.Verified),
                "rejected" => query.Where(p => p.Status == PaymentStatus.Rejected),
                "evidence" => query.Where(p => p.Status == PaymentStatus.AdditionalEvidenceRequired),
                "mismatch" => query.Where(p => p.OcrVerifications.Where(o => o.VerificationPurpose == OcrVerificationPurposes.PaymentProof).OrderByDescending(o => o.ProcessedAt).ThenByDescending(o => o.Id).Select(o => o.VerificationResult).FirstOrDefault() == OcrVerificationResults.MismatchDetected),
                "ocrfailed" => query.Where(p => p.OcrVerifications.Where(o => o.VerificationPurpose == OcrVerificationPurposes.PaymentProof).OrderByDescending(o => o.ProcessedAt).ThenByDescending(o => o.Id).Select(o => o.VerificationResult).FirstOrDefault() == OcrVerificationResults.OcrFailed),
                _ => query.Where(p => p.Status == PaymentStatus.Pending)
            };

            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                var parts = term.Split('-');
                var codeId = parts.Length == 3 && parts[0].Equals("BK", StringComparison.OrdinalIgnoreCase) && int.TryParse(parts[2], out var parsedId) ? parsedId : -1;
                var codeYear = parts.Length == 3 && int.TryParse(parts[1], out var parsedYear) ? parsedYear : -1;
                query = query.Where(p => p.Id.ToString().Contains(term) || p.BookingId.ToString().Contains(term) ||
                    (p.BookingId == codeId && p.Booking!.CreatedAt.Year == codeYear) ||
                    (p.Booking!.Client!.FullName.Contains(term)) ||
                    (p.TransactionReference != null && p.TransactionReference.Contains(term)));
            }
            if (!string.IsNullOrWhiteSpace(paymentMethod)) query = query.Where(p => p.PaymentMethod == paymentMethod);
            if (date.HasValue) query = query.Where(p => p.UploadedAt.Date == date.Value.Date);

            ViewBag.Filter = filter; ViewBag.Search = q; ViewBag.PaymentMethod = paymentMethod; ViewBag.Date = date?.ToString("yyyy-MM-dd");
            var pagination = new QueuePaginationViewModel(await query.CountAsync(), page, pageSize, nameof(PendingVerification),
                new() { ["filter"] = filter, ["q"] = q ?? "", ["paymentMethod"] = paymentMethod ?? "", ["date"] = date?.ToString("yyyy-MM-dd") ?? "", ["sortBy"] = sortBy })
            {
                AwaitingReviewCount = await query.CountAsync(p => p.Status == PaymentStatus.Pending),
                OcrAttentionCount = await query.CountAsync(p => p.OcrVerifications.Where(o => o.VerificationPurpose == OcrVerificationPurposes.PaymentProof)
                    .OrderByDescending(o => o.ProcessedAt).ThenByDescending(o => o.Id).Select(o => o.VerificationResult).FirstOrDefault() == OcrVerificationResults.MismatchDetected ||
                    p.OcrVerifications.Where(o => o.VerificationPurpose == OcrVerificationPurposes.PaymentProof)
                    .OrderByDescending(o => o.ProcessedAt).ThenByDescending(o => o.Id).Select(o => o.VerificationResult).FirstOrDefault() == OcrVerificationResults.OcrFailed)
            };
            ViewData["QueuePage"] = pagination;
            if (pagination.TotalCount == 0)
                ViewBag.HasOtherPayments = await _context.Payments.AsNoTracking().AnyAsync();
            var sortedPayments = sortBy == "oldest"
                ? query.OrderBy(p => p.UploadedAt).ThenBy(p => p.Id)
                : query.OrderByDescending(p => p.UploadedAt).ThenByDescending(p => p.Id);
            var payments = await sortedPayments
                .Skip(pagination.Skip).Take(pagination.PageSize).ToListAsync();
            return View(payments);
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> Verify(int? id)
        {
            if (id == null) return NotFound();

            var payment = await _context.Payments
                .Include(p => p.Booking)
                    .ThenInclude(b => b!.Client)
                .Include(p => p.Booking)
                    .ThenInclude(b => b!.Service)
                .Include(p => p.Booking)
                    .ThenInclude(b => b!.TimelineEvents)
                .Include(p => p.OcrVerifications)
                .Include(p => p.ProofRevisions)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (payment == null) return NotFound();
            ViewBag.FinancialSummary = await _financialService.GetSummaryAsync(payment.BookingId);
            ViewBag.ExpectedReceiver = _configuration["OcrVerification:ExpectedReceiver"] ?? "Aries Magic";
            ViewBag.PriorityClaim = await _context.PaymentPriorityClaims.AsNoTracking()
                .Include(c => c.Memberships).ThenInclude(m => m.Window)
                .FirstOrDefaultAsync(c => c.PaymentId == payment.Id);
            ViewBag.PriorityEnabled = PaymentPriorityEnabled;
            return View(payment);
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("account")]
        [NonAction]
        public async Task<IActionResult> ReanalyzeProof(int id)
        {
            var payment = await _context.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            if (payment == null) return NotFound();
            if (payment.Status is not (PaymentStatus.Pending or PaymentStatus.AdditionalEvidenceRequired))
            {
                TempData["Error"] = "Only unverified payment proofs can be reanalyzed.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            try
            {
                var proofPath = GetFinancialProofPhysicalPath(payment.ProofImagePath);
                if (!System.IO.File.Exists(proofPath)) throw new FileNotFoundException();
                var ocr = await AnalyzePaymentProofAsync(payment, proofPath);
                _context.OcrVerifications.Add(ocr);
                await _context.SaveChangesAsync();
                await LogActivityAsync(SystemActivityType.OcrAnalysisCompleted,
                    $"Owner reanalyzed proof for payment #{id}; no payment was approved or credited.",
                    id.ToString(), "Payment", new { ocr.VerificationResult, ocr.IsDuplicateReference, ocr.IsDuplicateImage });
                TempData["Success"] = "Proof reanalyzed. Review the latest OCR result manually; no payment amount or status was changed.";
            }
            catch (Exception)
            {
                TempData["Error"] = "This proof could not be reanalyzed. Request a clearer image or continue with manual review.";
            }
            return RedirectToAction(nameof(Verify), new { id });
        }

        [HttpPost, ActionName("Verify")]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyConfirmed(int id, decimal? verifiedAmount, string? amountCorrectionReason, string? correctedReference, bool duplicateOverrideConfirmed = false, string? duplicateOverrideReason = null, DateTime? verifiedTransactionLocal = null, bool officialHistoryConfirmed = false, bool originalReceiptConfirmed = false)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var payment = await _context.Payments
                .Include(p => p.Booking)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (payment == null) return NotFound();

            // A persisted claim must never fall through to the legacy immediate-confirmation
            // path, including when the feature has been disabled after a claim was created.
            var claim = await _context.PaymentPriorityClaims.FirstOrDefaultAsync(c => c.PaymentId == id);
            if (claim != null)
            {
                if (!PaymentPriorityEnabled)
                {
                    TempData["Error"] = "This payment requires priority review, which is currently unavailable. Contact the administrator.";
                    return RedirectToAction(nameof(Verify), new { id });
                }
                return await VerifyPriorityClaimAsync(payment, claim, verifiedAmount, amountCorrectionReason,
                    correctedReference, verifiedTransactionLocal, officialHistoryConfirmed, originalReceiptConfirmed, transaction);
            }

            if (payment.Status != PaymentStatus.Pending)
            {
                TempData["Error"] = "Only pending payments can be verified.";
                return RedirectToAction(nameof(PendingVerification));
            }

            var confirmedAmount = verifiedAmount ?? payment.Amount;
            if (confirmedAmount <= 0m || confirmedAmount != decimal.Round(confirmedAmount, 2) || confirmedAmount > 1000000m)
            {
                TempData["Error"] = "Enter a positive Owner-confirmed payment amount with no more than two decimal places.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            var expectedAtUpload = payment.ExpectedAmountAtUpload ?? payment.Amount;
            var ownerReference = correctedReference is null ? payment.TransactionReference : correctedReference.Trim();
            if (ownerReference?.Length > 100 || (ownerReference is { Length: > 0 } &&
                !System.Text.RegularExpressions.Regex.IsMatch(ownerReference, @"^[A-Za-z0-9/_.\- ]+$")))
            {
                TempData["Error"] = "Enter a valid transaction reference, up to 100 characters.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            var amountChanged = confirmedAmount != expectedAtUpload;
            var referenceChanged = !string.Equals(ownerReference, payment.TransactionReference, StringComparison.Ordinal);
            if ((amountChanged || referenceChanged) && (string.IsNullOrWhiteSpace(amountCorrectionReason) || amountCorrectionReason.Trim().Length is < 10 or > 1000))
            {
                TempData["Error"] = "Explain any Owner correction to the amount or reference (10 to 1,000 characters).";
                return RedirectToAction(nameof(Verify), new { id });
            }
            var financialBefore = await _financialService.GetSummaryAsync(payment.BookingId);
            var latestOcr = await _context.OcrVerifications.AsNoTracking()
                .Where(o => o.PaymentId == payment.Id && o.VerificationPurpose == OcrVerificationPurposes.PaymentProof)
                .OrderByDescending(o => o.ProcessedAt).FirstOrDefaultAsync();
            var detectedAmount = latestOcr?.ExtractedAmount;
            if (PaymentPriorityEnabled)
            {
                if (!await AcquirePaymentReferenceLockAsync(transaction))
                {
                    TempData["Error"] = "Payment review is busy. Refresh and try again.";
                    return RedirectToAction(nameof(Verify), new { id });
                }
                if (!string.IsNullOrWhiteSpace(ownerReference))
                {
                    var priorityReferences = await _context.PaymentPriorityClaims.AsNoTracking()
                        .Where(c => c.PaymentId != payment.Id && c.VerifiedReference != null)
                        .Select(c => c.VerifiedReference!).ToListAsync();
                    if (priorityReferences.Any(r => NormalizePriorityReference(r) == NormalizePriorityReference(ownerReference)))
                    {
                        TempData["Error"] = "This reference is linked to a priority claim. Investigate it before resolving payment.";
                        return RedirectToAction(nameof(Verify), new { id });
                    }
                }
            }
            var usedReference = !string.IsNullOrWhiteSpace(ownerReference) && await _context.Payments.AsNoTracking()
                .AnyAsync(p => p.Id != payment.Id && p.Status == PaymentStatus.Verified && p.TransactionReference == ownerReference);
            var usedImage = !string.IsNullOrWhiteSpace(latestOcr?.ProofSha256) && await _context.OcrVerifications.AsNoTracking()
                .AnyAsync(o => o.PaymentId != payment.Id && o.ProofSha256 == latestOcr.ProofSha256 &&
                    o.Payment != null && o.Payment.Status == PaymentStatus.Verified);
            if ((usedReference || usedImage) && (!duplicateOverrideConfirmed ||
                string.IsNullOrWhiteSpace(duplicateOverrideReason) || duplicateOverrideReason.Trim().Length is < 12 or > 500))
            {
                TempData["Error"] = "This reference or receipt was used for a previously verified payment. Investigate and record an Owner override reason (12–500 characters) before crediting it again.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            if (confirmedAmount > financialBefore.RemainingBalance)
            {
                TempData["Error"] = $"Payment amount exceeds the remaining balance of ₱{financialBefore.RemainingBalance:N2}. Manual review required. Do not approve this payment until the discrepancy is resolved.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            if (financialBefore.TotalVerifiedPayments <= 0 && financialBefore.RemainingBalance > FixedDownpaymentAmount && confirmedAmount < FixedDownpaymentAmount)
            {
                TempData["Error"] = "Minimum down payment is ₱2,000.";
                return RedirectToAction(nameof(Verify), new { id });
            }

            var recordedSlotUnavailable = payment.Booking?.RefundEligible == true
                && payment.Booking.RefundEligibilityPaymentId == payment.Id
                && payment.Booking.RefundEligibilityReason == "PaymentReceivedSlotUnavailable";
            if (payment.Booking != null && financialBefore.TotalVerifiedPayments <= 0 && !recordedSlotUnavailable
                && payment.Booking.Status == BookingStatus.AwaitingVerification)
            {
                // The day-owned lock protects both adjacent travel links. Lock adjacent dates
                // too when the event's buffered interval crosses midnight, always in date order.
                var lockedStart = payment.Booking.StartTime;
                var lockedEnd = payment.Booking.EndTime;
                var lockedDate = payment.Booking.EventDate;
                foreach (var date in BookingSchedulePolicy.LockDates(payment.Booking))
                {
                    var scheduleLock = await _scheduleApplicationLock.AcquireAsync(date);
                    if (!scheduleLock.Acquired)
                    {
                        TempData["Error"] = scheduleLock.ErrorMessage;
                        return RedirectToAction(nameof(Verify), new { id });
                    }
                }

                // This is the final availability check. The lock is transaction-owned,
                // so it is held through the booking confirmation below.
                await _context.Entry(payment).ReloadAsync();
                await _context.Entry(payment.Booking).ReloadAsync();
                if (payment.Status != PaymentStatus.Pending || payment.Booking.Status != BookingStatus.AwaitingVerification
                    || payment.Booking.EventDate != lockedDate || payment.Booking.StartTime != lockedStart || payment.Booking.EndTime != lockedEnd)
                {
                    TempData["Error"] = "This payment or booking was already processed. Refresh the review page.";
                    return RedirectToAction(nameof(PendingVerification));
                }
                if (!VenueLocationPolicy.CanOpenPayment(payment.Booking, _venueDistanceService))
                {
                    TempData["Error"] = "The venue must be verified and within the service area before payment is confirmed.";
                    return RedirectToAction(nameof(Verify), new { id });
                }
                financialBefore = await _financialService.GetSummaryAsync(payment.BookingId);
                var booking = payment.Booking;
                var occupied = await _context.Bookings.CountAsync(b => b.Status == BookingStatus.Confirmed
                    && b.Id != booking.Id && b.EventDate.Date == booking.EventDate.Date);
                var blocked = await _context.BlockedDates.AnyAsync(d => d.Date.Date == booking.EventDate.Date);
                var conflicts = await HasPaidScheduleConflict(booking.Id, booking.StartTime, booking.EndTime, payment);
                if (blocked || conflicts || occupied >= await DateBookingCapacity.EffectiveLimitAsync(_context, booking.EventDate))
                {
                    TempData["Error"] = "This date is unavailable. Resolve the booking schedule before verifying payment.";
                    return RedirectToAction(nameof(Verify), new { id });
                }
                var reservations = await BookingSchedulePolicy.ScheduleOccupancy(
                        _context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking())
                    .Where(b => b.Id != booking.Id && b.EventDate.Date == booking.EventDate.Date).ToListAsync();
                // Later overlapping pending proofs lose to this proof by the established upload
                // priority; leaving them in the route would make both reviews mutually impossible.
                // Nonoverlapping pending reservations still affect both adjacent travel links.
                var priorityIds = await PriorityScheduleOccupancy(payment)
                    .Where(b => b.EventDate.Date == booking.EventDate.Date).Select(b => b.Id).ToListAsync();
                reservations.RemoveAll(b => !priorityIds.Contains(b.Id)
                    && BookingSchedulePolicy.OverlapsWithBuffer(booking.StartTime, booking.EndTime, b.StartTime, b.EndTime));
                var travelError = BookingSchedulePolicy.InsertionTravelError(booking, reservations, _venueDistanceService);
                if (travelError != null)
                {
                    TempData["Error"] = travelError;
                    return RedirectToAction(nameof(Verify), new { id });
                }
            }

            var previousStatus = payment.Status;
            payment.ExpectedAmountAtUpload ??= expectedAtUpload;
            payment.Amount = confirmedAmount;
            payment.TransactionReference = string.IsNullOrWhiteSpace(ownerReference) ? null : ownerReference;
            if (amountChanged || referenceChanged)
            {
                var correctionNote = "Owner corrected submitted payment details: " + amountCorrectionReason!.Trim();
                payment.ReviewerNote = correctionNote.Length > 1000 ? correctionNote[..1000] : correctionNote;
            }
            payment.Status = PaymentStatus.Verified;
            var verificationAtUtc = DateTime.UtcNow;
            payment.VerifiedAt = DateTime.Now;
            payment.InitialVerificationAtUtc ??= financialBefore.TotalVerifiedPayments <= 0m ? verificationAtUtc : null;
            payment.VerifiedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            payment.VerifiedByUserName = User.Identity?.Name;

            if (payment.Booking != null && !recordedSlotUnavailable)
            {
                if (financialBefore.TotalVerifiedPayments <= 0 && payment.Booking.Status == BookingStatus.AwaitingVerification)
                    payment.Booking.Status = BookingStatus.Confirmed;

                _context.BookingTimelines.Add(new BookingTimeline
                {
                    BookingId = payment.Booking.Id,
                    EventType = TimelineEventType.PaymentVerified,
                    Notes = "Authorized reviewer verified payment proof after OCR-assisted review.",
                    CreatedAt = DateTime.Now
                });

                if (financialBefore.TotalVerifiedPayments <= 0)
                {
                    _context.BookingTimelines.Add(new BookingTimeline
                    {
                        BookingId = payment.Booking.Id,
                        EventType = TimelineEventType.BookingConfirmed,
                        Notes = "Booking confirmed after manually verified downpayment.",
                        CreatedAt = DateTime.Now
                    });
                }
            }

            await _context.SaveChangesAsync();
            await LogActivityAsync(SystemActivityType.PaymentVerified, $"Payment #{payment.Id} approved by Owner after OCR-assisted review.", payment.Id.ToString(), "Payment", new { PreviousStatus = previousStatus, NewStatus = payment.Status, OwnerUserId = payment.VerifiedByUserId, OwnerName = payment.VerifiedByUserName, ReviewNotes = payment.ReviewerNote, payment.Amount, ExpectedAtUpload = expectedAtUpload, OcrDetectedAmount = detectedAmount, AmountCorrected = amountChanged, ReferenceCorrected = referenceChanged, DuplicateOverride = usedReference || usedImage, DuplicateOverrideReason = (usedReference || usedImage) ? duplicateOverrideReason?.Trim() : null });
            var financialAfter = await _financialService.GetSummaryAsync(payment.BookingId);
            if (payment.Booking != null && !string.IsNullOrWhiteSpace(payment.Booking.ApplicationUserId))
            {
                var notificationTitle = recordedSlotUnavailable
                    ? "Payment Verified — Schedule Unavailable"
                    : financialAfter.IsFullyPaid
                    ? "Payment Complete"
                    : financialBefore.TotalVerifiedPayments <= 0 ? "Down Payment Verified" : "Payment Verified";
                var notificationMessage = recordedSlotUnavailable
                    ? "The Owner verified your payment, but another Client had already secured the requested overlapping slot. Your payment is eligible for Owner refund review; submit a request from the booking details."
                    : financialAfter.IsFullyPaid
                    ? "Your booking is now fully paid."
                    : $"Your payment of ₱{payment.Amount:N2} has been verified. Remaining Balance: ₱{financialAfter.RemainingBalance:N2}.";
                await CreateNotificationAsync(payment.Booking.ApplicationUserId, notificationTitle, notificationMessage,
                    recordedSlotUnavailable ? "/Bookings/MyBookings" : "/Payments/MyUploads");
            }

            if (payment.Booking != null && financialBefore.TotalVerifiedPayments <= 0 && !recordedSlotUnavailable)
            {
                var bookingWithClient = await _context.Bookings
                    .Include(b => b.Client)
                    .Include(b => b.Service)
                    .FirstOrDefaultAsync(b => b.Id == payment.Booking.Id);

                if (bookingWithClient != null &&
                    bookingWithClient.Client != null &&
                    !string.IsNullOrWhiteSpace(bookingWithClient.Client.Email))
                {
                    var contractPdf =
                        _contractPdfService.GenerateContractPdf(bookingWithClient);

                    await _emailOutbox.EnqueueAsync(
                        $"payment-verified:{payment.Id}",
                        bookingWithClient.Client.Email,
                        "Aries Magic - Booking Confirmation and Contract Agreement",
                        $@"
                        <h2>Booking Confirmed</h2>
                        <p>Your payment has been verified successfully.</p>
                        <p>Your booking is now confirmed.</p>
                        <p>Attached is your official Contract Agreement and Booking Receipt.</p>
                        <p>Thank you for choosing Aries Magic.</p>",
                        contractPdf,
                        $"ContractAgreement-BK-{bookingWithClient.CreatedAt.Year}-{bookingWithClient.Id:D3}.pdf");
                }
            }

            await transaction.CommitAsync();
            return RedirectToAction(nameof(PendingVerification));
        }

        private static string NormalizePriorityReference(string value) =>
            new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

        private async Task<bool> AcquirePaymentReferenceLockAsync(IDbContextTransaction transaction)
        {
            if (!_context.Database.IsSqlServer()) return false;
            await using var command = _context.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource = 'AriesMagic:PaymentReference', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000; SELECT @result;";
            return Convert.ToInt32(await command.ExecuteScalarAsync()) >= 0;
        }

        // Verification records the received funds and verified facts only. Allocation,
        // cancellation-window anchoring and confirmation belong to the competition finalizer.
        private async Task<IActionResult> VerifyPriorityClaimAsync(
            Payment payment, PaymentPriorityClaim claim, decimal? verifiedAmount,
            string? amountCorrectionReason, string? correctedReference, DateTime? verifiedTransactionLocal,
            bool officialHistoryConfirmed, bool originalReceiptConfirmed,
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
        {
            IActionResult ReviewError(string message)
            {
                TempData["Error"] = message;
                return RedirectToAction(nameof(Verify), new { id = payment.Id });
            }

            if (payment.Status != PaymentStatus.Pending || payment.Booking == null ||
                claim.Eligibility != PaymentClaimEligibility.Unresolved ||
                claim.Allocation is PaymentClaimAllocation.Winner or PaymentClaimAllocation.Lost)
                return ReviewError("This payment has already been processed. Refresh the review page.");
            if (!officialHistoryConfirmed || !originalReceiptConfirmed || !verifiedTransactionLocal.HasValue)
                return ReviewError("Confirm the official GCash transaction and the original submitted receipt, including its transaction date and time.");
            if (string.IsNullOrWhiteSpace(claim.AcceptedProofSha256))
                return ReviewError("The original receipt evidence cannot be established. Leave this payment unresolved for investigation.");

            DateTime transactionUtc;
            try
            {
                transactionUtc = TimeZoneInfo.ConvertTimeToUtc(
                    DateTime.SpecifyKind(verifiedTransactionLocal.Value, DateTimeKind.Unspecified), FeedbackPolicy.BusinessZone);
            }
            catch (ArgumentException)
            {
                return ReviewError("Enter a valid transaction date and time in Philippine time.");
            }
            var acceptedUtc = DateTime.SpecifyKind(claim.ReceiptAcceptedAtUtc, DateTimeKind.Utc);
            if (transactionUtc > acceptedUtc || transactionUtc > DateTime.UtcNow ||
                claim.SubmissionWindowSeconds <= 0 || transactionUtc > DateTime.MaxValue.AddSeconds(-claim.SubmissionWindowSeconds))
                return ReviewError("The verified transaction time is inconsistent with the recorded receipt submission. Investigate before approving.");

            var amount = verifiedAmount ?? payment.Amount;
            var expected = payment.ExpectedAmountAtUpload ?? payment.Amount;
            var reference = correctedReference?.Trim() ?? "";
            if (!string.Equals(payment.PaymentMethod, "GCash", StringComparison.OrdinalIgnoreCase))
                return ReviewError("This priority policy requires a verified GCash transaction. Leave this payment for resolution.");
            if (amount <= 0m || amount != decimal.Round(amount, 2) || amount > 1000000m)
                return ReviewError("Enter a valid Owner-confirmed payment amount.");
            if (reference.Length is < 1 or > 100 || !System.Text.RegularExpressions.Regex.IsMatch(reference, @"^[A-Za-z0-9/_.\- ]+$"))
                return ReviewError("Enter the GCash reference confirmed in the official transaction history.");
            var normalizedReference = NormalizePriorityReference(reference);
            if (normalizedReference.Length == 0)
                return ReviewError("Enter the GCash reference confirmed in the official transaction history.");
            if ((amount != expected || !string.Equals(reference, payment.TransactionReference, StringComparison.Ordinal)) &&
                (string.IsNullOrWhiteSpace(amountCorrectionReason) || amountCorrectionReason.Trim().Length is < 10 or > 1000))
                return ReviewError("Explain any Owner correction to the amount or reference (10 to 1,000 characters).");

            if (!await AcquirePaymentReferenceLockAsync(transaction))
                return ReviewError("Payment review is busy. Refresh and try again.");
            if (!await LockAndReloadScheduleAsync(payment.Booking))
                return ReviewError("The schedule changed or is being updated. Refresh and try again.");
            await _context.Entry(payment).ReloadAsync();
            await _context.Entry(claim).ReloadAsync();
            if (payment.Status != PaymentStatus.Pending || claim.Eligibility != PaymentClaimEligibility.Unresolved ||
                claim.Allocation is PaymentClaimAllocation.Winner or PaymentClaimAllocation.Lost)
                return ReviewError("This payment has already been processed. Refresh the review page.");

            var originalRevisions = await _context.PaymentProofRevisions.AsNoTracking()
                .Where(r => r.PaymentId == payment.Id).ToListAsync();
            var proofIntegrity = await OriginalPaymentProofVerifier.VerifyAsync(payment.Id,
                payment.ProofImagePath, originalRevisions, claim.AcceptedProofStoredPath,
                claim.AcceptedProofSha256, PrivateProofRoot(), HttpContext.RequestAborted);
            if (proofIntegrity != OriginalPaymentProofVerifier.Result.Match)
                return ReviewError("The original receipt could not be verified. Keep the claim unresolved for investigation.");

            // Read the full verified-reference ranges in this SERIALIZABLE transaction.
            // Normalization also catches punctuation/case variations in legacy records.
            // Concurrent reviewers cannot both commit a conflicting new verified reference.
            var priorReferences = await _context.Payments.AsNoTracking()
                .Where(p => p.Id != payment.Id && p.Status == PaymentStatus.Verified && p.TransactionReference != null)
                .Select(p => p.TransactionReference!).ToListAsync();
            var priorClaimReferences = await _context.PaymentPriorityClaims.AsNoTracking()
                .Where(c => c.PaymentId != payment.Id && c.VerifiedReference != null)
                .Select(c => c.VerifiedReference!).ToListAsync();
            if (priorReferences.Concat(priorClaimReferences).Any(r => NormalizePriorityReference(r) == normalizedReference))
                return ReviewError("This transaction reference is already recorded. Investigate the payment before resolving it.");

            var financial = await _financialService.GetSummaryAsync(payment.BookingId);
            if (amount > financial.RemainingBalance ||
                (financial.TotalVerifiedPayments <= 0 && financial.RemainingBalance > FixedDownpaymentAmount && amount < FixedDownpaymentAmount))
                return ReviewError("The verified amount does not meet the booking's payment requirements. Investigate before approving.");

            var nowUtc = DateTime.UtcNow;
            var deadlineUtc = transactionUtc.AddSeconds(claim.SubmissionWindowSeconds);
            var bookingDeadlineUtc = await InitialPaymentWindowPolicy.GetDeadlineUtcAsync(_context, payment.BookingId);
            if (!bookingDeadlineUtc.HasValue)
                return ReviewError("The booking payment deadline cannot be established. Leave this payment unresolved for investigation.");
            var priorityPolicy = new PaymentPriorityPolicy(new PaymentPriorityOptions
            {
                ReceiptSubmissionWindow = TimeSpan.FromSeconds(claim.SubmissionWindowSeconds)
            });
            var eligible = priorityPolicy.IsEligibleForBooking(new DateTimeOffset(transactionUtc),
                new DateTimeOffset(acceptedUtc), new DateTimeOffset(DateTime.SpecifyKind(bookingDeadlineUtc.Value, DateTimeKind.Utc)));
            claim.VerifiedTransactionAtUtc = transactionUtc;
            claim.SubmissionDeadlineUtc = deadlineUtc;
            claim.VerifiedAtUtc = nowUtc;
            claim.VerifiedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            claim.VerificationSource = "OwnerOfficialGCashHistory";
            claim.VerifiedReference = normalizedReference;
            claim.Eligibility = eligible ? PaymentClaimEligibility.Eligible : PaymentClaimEligibility.Late;
            payment.ExpectedAmountAtUpload ??= expected;
            payment.Amount = amount;
            payment.TransactionReference = reference;
            payment.Status = PaymentStatus.Verified;
            payment.VerifiedAt = DateTime.Now;
            payment.VerifiedByUserId = claim.VerifiedByUserId;
            payment.VerifiedByUserName = User.Identity?.Name;
            if (!string.IsNullOrWhiteSpace(amountCorrectionReason)) payment.ReviewerNote = amountCorrectionReason.Trim();
            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = payment.BookingId,
                EventType = TimelineEventType.PaymentVerified,
                Notes = "Owner verified payment against official GCash history; slot allocation remains pending.",
                CreatedAt = nowUtc
            });
            await _context.SaveChangesAsync();
            await LogActivityAsync(SystemActivityType.PaymentVerified,
                $"Payment #{payment.Id} verified against official GCash history; allocation pending.",
                payment.Id.ToString(), "Payment", new { claim.Eligibility, claim.VerifiedAtUtc, claim.VerifiedByUserId });
            if (!string.IsNullOrWhiteSpace(payment.Booking.ApplicationUserId))
                await CreateNotificationAsync(payment.Booking.ApplicationUserId, "Payment verified",
                    claim.Eligibility == PaymentClaimEligibility.Late
                        ? "A payment deadline has passed. Your payment requires resolution."
                        : "Your payment is verified and your slot is awaiting allocation.", "/Payments/MyUploads");
            await transaction.CommitAsync();
            return RedirectToAction(nameof(PendingVerification));
        }

        [HttpPost, ActionName("Reject")]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        [NonAction]
        public async Task<IActionResult> RejectConfirmed(int id, string? rejectionReason)
        {
            if (string.IsNullOrWhiteSpace(rejectionReason) || rejectionReason.Trim().Length > 1000)
            {
                TempData["Error"] = "Enter a rejection reason between 1 and 1,000 characters.";
                return RedirectToAction(nameof(Verify), new { id });
            }
            rejectionReason = rejectionReason.Trim();

            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var payment = await _context.Payments
                .Include(p => p.Booking)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (payment == null) return NotFound();

            if (payment.Status != PaymentStatus.Pending)
            {
                TempData["Error"] = "Only pending payments can be rejected.";
                return RedirectToAction(nameof(PendingVerification));
            }

            var previousStatus = payment.Status;
            payment.Status = PaymentStatus.Rejected;
            payment.RejectionReason = rejectionReason;
            payment.ReviewerNote = rejectionReason;
            payment.VerifiedAt = DateTime.UtcNow;
            payment.VerifiedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            payment.VerifiedByUserName = User.Identity?.Name;

            var rejectionFinancial = await _financialService.GetSummaryAsync(payment.BookingId);
            if (payment.Booking != null && rejectionFinancial.TotalVerifiedPayments <= 0 && payment.Booking.Status == BookingStatus.AwaitingVerification)
                payment.Booking.Status = BookingStatus.AwaitingDownpayment;

            await _context.SaveChangesAsync();

            if (payment.Booking != null && !string.IsNullOrWhiteSpace(payment.Booking.ApplicationUserId))
            {
                await CreateNotificationAsync(
                    payment.Booking.ApplicationUserId,
                    rejectionFinancial.TotalVerifiedPayments <= 0 ? "Payment Rejected" : "Additional Payment Rejected",
                    rejectionFinancial.TotalVerifiedPayments <= 0
                        ? "Your payment proof was rejected. Please upload a new downpayment proof."
                        : $"Your additional payment proof was rejected. Your previously verified payments remain unchanged. Remaining Balance: ₱{rejectionFinancial.RemainingBalance:N2}.",
                    "/Payments/MyUploads");
            }

            if (payment.Booking != null)
            {
                var bookingWithClient = await _context.Bookings
                    .Include(b => b.Client)
                    .FirstOrDefaultAsync(b => b.Id == payment.Booking.Id);

                if (bookingWithClient != null && bookingWithClient.Client != null)
                {
                    await _emailOutbox.EnqueueAsync(
                        $"payment-rejected:{payment.Id}",
                        bookingWithClient.Client.Email,
                        "Payment Rejected",
                        $@"
                        <h2>Your Payment Was Rejected</h2>
                        <p>Your payment proof was rejected.</p>
                        <p>Reason: {System.Net.WebUtility.HtmlEncode(rejectionReason)}</p>
                        <p>Please upload a new proof of downpayment.</p>");
                }
            }
            await LogActivityAsync(SystemActivityType.PaymentRejected, $"Payment #{payment.Id} rejected by Owner after manual review.", payment.Id.ToString(), "Payment", new { PreviousStatus = previousStatus, NewStatus = payment.Status, OwnerUserId = payment.VerifiedByUserId, OwnerName = payment.VerifiedByUserName, ReviewNotes = rejectionReason, payment.Amount });
            await transaction.CommitAsync();
            TempData["Success"] = rejectionFinancial.TotalVerifiedPayments <= 0 ? "Payment rejected and booking returned to downpayment." : "Additional payment rejected. Existing verified balance was not changed.";
            return RedirectToAction(nameof(PendingVerification));
        }

        [Authorize(Roles = "Client")]
        public async Task<IActionResult> RequestRefund(int? bookingId)
        {
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var model = new RefundRequestViewModel
            {
                FixedRefundAmount = FixedDownpaymentAmount,
                Bookings = await GetRefundableBookingsAsync(appUserId)
            };
            if (bookingId.HasValue) {
                var match=model.Bookings.FirstOrDefault(x=>x.Text.StartsWith($"BK-{DateTime.Now.Year}-{bookingId.Value:D3}",StringComparison.Ordinal));
                if(match!=null&&int.TryParse(match.Value,out var paymentId))model.PaymentId=paymentId;
            }

            return View(model);
        }

        [HttpPost]
        [Authorize(Roles = "Client")]
        [ValidateAntiForgeryToken]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("uploads")]
        public async Task<IActionResult> RequestRefund(RefundRequestViewModel model)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            model.Bookings = await GetRefundableBookingsAsync(appUserId);
            if (!model.RefundAcknowledged)
                ModelState.AddModelError(nameof(model.RefundAcknowledged),
                    "Acknowledge that your refund request requires Owner review.");

            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var originalPayment = await _context.Payments.Include(p => p.Booking)
                .FirstOrDefaultAsync(p => p.Id == model.PaymentId && p.Booking != null && p.Booking.ApplicationUserId == appUserId);
            var booking=originalPayment?.Booking;
            var eligiblePaymentIds=await GetRefundEligiblePaymentIdsAsync(appUserId);
            if (originalPayment == null || booking == null || !eligiblePaymentIds.Contains(model.PaymentId))
            {
                ModelState.AddModelError("", "Selected payment is not linked to an eligible refund scenario.");
                return View(model);
            }
            if (await _context.RefundRequests.AnyAsync(r=>r.OriginalPaymentId==originalPayment.Id))
            {
                ModelState.AddModelError("", "A refund request already exists for this eligible payment.");
                return View(model);
            }
            if (originalPayment.Status != PaymentStatus.Verified)
            {
                ModelState.AddModelError("", "The eligible payment is not available for refund review.");
                return View(model);
            }
            var eligibilityReason=booking.RefundEligible&&booking.RefundEligibilityPaymentId==originalPayment.Id
                ? booking.RefundEligibilityReason : "PaymentReceivedSlotUnavailable";

            var refundRequest = new RefundRequest
            {
                BookingId = booking.Id,
                OriginalPaymentId = originalPayment.Id,
                OriginalPayment = originalPayment,
                Amount = originalPayment.Amount,
                GCashAccountName = model.GCashAccountName.Trim(),
                GCashNumber = model.GCashNumber.Trim(),
                PaymentProofImagePath = originalPayment.ProofImagePath,
                EligibilityReason = eligibilityReason,
                ClientReason = "System-recorded eligibility: " + eligibilityReason,
                Status = RefundStatus.UnderReview,
                RequestedAt = DateTime.Now
            };

            _context.RefundRequests.Add(refundRequest);

            _context.BookingTimelines.Add(new BookingTimeline
            {
                BookingId = booking.Id,
                EventType = TimelineEventType.RefundRequested,
                Notes = "Client submitted a refund request.",
                CreatedAt = DateTime.Now
            });

            await _context.SaveChangesAsync();
            var refundOcr = await _ocrService.AnalyzeAsync(new OcrAnalysisRequest
            {
                PaymentId = originalPayment.Id, RefundRequestId = refundRequest.Id, VerificationPurpose = OcrVerificationPurposes.RefundSupport,
                FilePath = GetFinancialProofPhysicalPath(originalPayment.ProofImagePath), ExpectedAmount = originalPayment.Amount, ExpectedPaymentMethod = originalPayment.PaymentMethod,
                ExpectedReceiver = _configuration["OcrVerification:ExpectedReceiver"] ?? "Aries Magic", SubmittedAt = refundRequest.RequestedAt
            });
            _context.OcrVerifications.Add(refundOcr);
            await _context.SaveChangesAsync();
            await NotifyInternalReviewersAsync("New Refund Request", $"Refund request RF-{refundRequest.Id:D4} for Booking #BK-{booking.Id} requires review. OCR result: {refundOcr.VerificationResult}.", $"/Payments/RefundReview/{refundRequest.Id}");
            await LogActivityAsync(SystemActivityType.RefundRequested, $"Refund request #{refundRequest.Id} submitted for booking #{booking.Id}.", refundRequest.Id.ToString(), "RefundRequest", new { refundOcr.VerificationResult });
            await transaction.CommitAsync();
            TempData["Success"] = "Your refund request has been submitted and is awaiting Owner review.";
            return RedirectToAction(nameof(MyRefundRequests));
        }

        [Authorize(Roles = "Client")]
        public async Task<IActionResult> MyRefundRequests()
        {
            var appUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            var requests = await _context.RefundRequests
                .AsNoTracking()
                .Include(r => r.Booking)
                    .ThenInclude(b => b!.Service)
                .Where(r => r.Booking != null && r.Booking.ApplicationUserId == appUserId)
                .OrderByDescending(r => r.RequestedAt)
                .ToListAsync();

            ViewBag.CanRequestRefund = (await GetRefundEligiblePaymentIdsAsync(appUserId)).Count > 0;
            return View(requests);
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> RefundRequests(string filter = "all", string? q = null, int page = 1, int pageSize = 5, string sortBy = "newest")
        {
            filter = filter is RefundStatus.Pending or RefundStatus.UnderReview or RefundStatus.Approved or RefundStatus.RefundProcessing or RefundStatus.Refunded or RefundStatus.Rejected ? filter : "all";
            q = q?.Trim();
            sortBy = string.Equals(sortBy, "oldest", StringComparison.OrdinalIgnoreCase) ? "oldest" : "newest";
            ViewBag.SortBy = sortBy;
            var query = _context.RefundRequests.AsNoTracking()
                .Include(r => r.Booking).ThenInclude(b => b!.Client)
                .Include(r => r.Booking).ThenInclude(b => b!.Service)
                .Include(r => r.OriginalPayment).Include(r => r.OcrVerifications).AsQueryable();
            if (filter == RefundStatus.UnderReview || filter == RefundStatus.Pending)
                query = query.Where(r => r.Status == RefundStatus.UnderReview || r.Status == RefundStatus.Pending);
            else if (!string.IsNullOrWhiteSpace(filter) && filter != "all")
                query = query.Where(r => r.Status == filter);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                var parts = term.Split('-');
                var codeId = parts.Length == 3 && parts[0].Equals("BK", StringComparison.OrdinalIgnoreCase) && int.TryParse(parts[2], out var parsedId) ? parsedId : -1;
                var codeYear = parts.Length == 3 && int.TryParse(parts[1], out var parsedYear) ? parsedYear : -1;
                query = query.Where(r => r.Id.ToString().Contains(term) || r.BookingId.ToString().Contains(term) ||
                    (r.BookingId == codeId && r.Booking!.CreatedAt.Year == codeYear) || r.Booking!.Client!.FullName.Contains(term) ||
                    (r.RefundReferenceNumber != null && r.RefundReferenceNumber.Contains(term)) ||
                    (r.OriginalPayment != null && r.OriginalPayment.TransactionReference != null && r.OriginalPayment.TransactionReference.Contains(term)));
            }
            ViewBag.Filter = filter; ViewBag.Search = q;
            var pagination = new QueuePaginationViewModel(await query.CountAsync(), page, pageSize, nameof(RefundRequests), new() { ["filter"] = filter, ["q"] = q ?? "", ["sortBy"] = sortBy })
            {
                AwaitingReviewCount = await query.CountAsync(r => r.Status == RefundStatus.Pending || r.Status == RefundStatus.UnderReview),
                AwaitingFinalVerificationCount = await query.CountAsync(r => r.Status == RefundStatus.RefundProcessing)
            };
            ViewData["QueuePage"] = pagination;
            if (pagination.TotalCount == 0)
                ViewBag.HasOtherRefundRequests = await _context.RefundRequests.AsNoTracking().AnyAsync();
            var sortedRefunds = sortBy == "oldest"
                ? query.OrderBy(r => r.RequestedAt).ThenBy(r => r.Id)
                : query.OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id);
            return View(await sortedRefunds
                .Skip(pagination.Skip).Take(pagination.PageSize).ToListAsync());
        }

        [Authorize(Roles = "Owner")]
        public async Task<IActionResult> RefundReview(int id)
        {
            var refund = await _context.RefundRequests.Include(r => r.Booking).ThenInclude(b => b!.Client).Include(r => r.Booking).ThenInclude(b => b!.Service).Include(r => r.OriginalPayment).Include(r => r.OcrVerifications).FirstOrDefaultAsync(r => r.Id == id);
            if (refund == null) return NotFound();
            ViewBag.FinancialSummary = await _financialService.GetSummaryAsync(refund.BookingId);
            return View(refund);
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ApproveRefund(int id)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var refund = await _context.RefundRequests
                .Include(r => r.Booking)
                .Include(r => r.OriginalPayment)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (refund == null) return NotFound();

            if (refund.Status != RefundStatus.Pending && refund.Status != RefundStatus.UnderReview)
            {
                TempData["Error"] = "Only refund requests under review can be approved.";
                return RedirectToAction(nameof(RefundRequests));
            }

            if (refund.OriginalPayment == null || refund.OriginalPayment.Status != PaymentStatus.Verified || refund.Amount <= 0)
            {
                TempData["Error"] = "A refund requires a verified original payment and a positive amount.";
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            var reserved = await _context.RefundRequests
                .Where(r => r.Id != id && r.OriginalPaymentId == refund.OriginalPaymentId &&
                    (r.Status == RefundStatus.Approved || r.Status == RefundStatus.RefundProcessing || r.Status == RefundStatus.Refunded))
                .SumAsync(r => (decimal?)(r.ApprovedAmount ?? r.Amount)) ?? 0m;
            var refundable = Math.Max(0m, refund.OriginalPayment.Amount - reserved);
            if (refund.Amount > refundable || refund.OriginalPayment.BookingId != refund.BookingId)
            {
                TempData["Error"] = "The requested refund exceeds the unrefunded original payment amount.";
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            var previousStatus = refund.Status;
            refund.Status = RefundStatus.Approved;
            refund.ApprovedAmount = Math.Min(refund.Amount, refund.OriginalPayment?.Amount ?? refund.Amount);
            refund.ProcessedAt = DateTime.Now;
            refund.ReviewedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            refund.ReviewedByUserName = User.Identity?.Name;

            await _context.SaveChangesAsync();

            if (refund.Booking != null && !string.IsNullOrWhiteSpace(refund.Booking.ApplicationUserId))
            {
                await CreateNotificationAsync(
                    refund.Booking.ApplicationUserId,
                    "Refund Request Approved",
                    "Your refund request was approved. Please wait for the owner to process the actual GCash refund.",
                    "/Payments/MyRefundRequests");
            }

            await LogActivityAsync(SystemActivityType.RefundApproved, $"Refund #{refund.Id} approved by Owner.", refund.Id.ToString(), "RefundRequest", new { PreviousStatus = previousStatus, NewStatus = refund.Status, OwnerUserId = refund.ReviewedByUserId, OwnerName = refund.ReviewedByUserName, ReviewNotes = refund.AdminRemarks, ApprovedAmount = refund.ApprovedAmount });
            await transaction.CommitAsync();
            TempData["Success"] = "Refund request approved by Owner.";
            return RedirectToAction(nameof(RefundRequests));
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("uploads")]
        public async Task<IActionResult> UploadRefundProof(int id, IFormFile refundProofImage)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var refund = await _context.RefundRequests
                .Include(r => r.Booking)
                .Include(r => r.OriginalPayment)
                .FirstOrDefaultAsync(r => r.Id == id);
            if (refund == null) return NotFound();
            if (refund.Status != RefundStatus.Approved && refund.Status != RefundStatus.RefundProcessing)
            {
                TempData["Error"] = "Refund confirmation proof can only be uploaded after approval.";
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            var validation = await ValidateProofImageAsync(refundProofImage);
            if (validation != null)
            {
                TempData["Error"] = validation;
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            var saved = await SavePrivateProofAsync(refundProofImage, "refund-confirmations");
            var previousStatus = refund.Status;
            refund.RefundProofImagePath = saved.StoredPath;
            refund.Status = RefundStatus.RefundProcessing;
            refund.ReviewedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            refund.ReviewedByUserName = User.Identity?.Name;
            await _context.SaveChangesAsync();
            await AnalyzeRefundProofAsync(refund, saved.PhysicalPath, OcrVerificationPurposes.RefundConfirmation);
            await LogActivityAsync(SystemActivityType.OcrAnalysisCompleted, $"Refund confirmation OCR completed for refund #{refund.Id} by Owner.", refund.Id.ToString(), "RefundRequest", new { PreviousStatus = previousStatus, NewStatus = refund.Status, OwnerUserId = refund.ReviewedByUserId, OwnerName = refund.ReviewedByUserName, ReviewNotes = refund.AdminRemarks });
            await transaction.CommitAsync();
            TempData["Success"] = "Refund proof uploaded and analyzed. Review the OCR result before completing the refund.";
            return RedirectToAction(nameof(RefundReview), new { id });
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MarkAsRefunded(int id)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var refund = await _context.RefundRequests
                .Include(r => r.Booking)
                .Include(r => r.OcrVerifications)
                .FirstOrDefaultAsync(r => r.Id == id);
            if (refund == null) return NotFound();
            if (refund.Status != RefundStatus.RefundProcessing || string.IsNullOrWhiteSpace(refund.RefundProofImagePath))
            {
                TempData["Error"] = "Upload refund confirmation proof before completing the refund.";
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            if (!refund.OcrVerifications.Any(o => o.VerificationPurpose == OcrVerificationPurposes.RefundConfirmation))
            {
                TempData["Error"] = "Refund confirmation OCR analysis is required before completion.";
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            var previousStatus = refund.Status;
            refund.Status = RefundStatus.Refunded;
            refund.ProcessedAt = DateTime.Now;
            refund.RefundCompletedAt = DateTime.Now;
            refund.ReviewedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            refund.ReviewedByUserName = User.Identity?.Name;
            await _context.SaveChangesAsync();
            if (refund.Booking != null && !string.IsNullOrWhiteSpace(refund.Booking.ApplicationUserId))
                await CreateNotificationAsync(refund.Booking.ApplicationUserId, "Refund Completed", "Your refund has been completed after manual verification of the refund proof.", "/Payments/MyRefundRequests");
            await LogActivityAsync(SystemActivityType.RefundProcessed, $"Refund #{refund.Id} completed by Owner after manual OCR-assisted verification.", refund.Id.ToString(), "RefundRequest", new { PreviousStatus = previousStatus, NewStatus = refund.Status, OwnerUserId = refund.ReviewedByUserId, OwnerName = refund.ReviewedByUserName, ReviewNotes = refund.AdminRemarks, CompletedAmount = refund.ApprovedAmount ?? refund.Amount });
            await transaction.CommitAsync();
            TempData["Success"] = "Refund marked as completed.";
            return RedirectToAction(nameof(RefundReview), new { id });
        }

        [HttpPost]
        [Authorize(Roles = "Owner")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RejectRefund(int id, string? rejectionReason)
        {
            if (string.IsNullOrWhiteSpace(rejectionReason) || rejectionReason.Trim().Length > 1000)
            {
                TempData["Error"] = "Enter a rejection reason between 1 and 1,000 characters.";
                return RedirectToAction(nameof(RefundReview), new { id });
            }
            rejectionReason = rejectionReason.Trim();

            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

            var refund = await _context.RefundRequests
                .Include(r => r.Booking)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (refund == null) return NotFound();

            if (refund.Status != RefundStatus.Pending && refund.Status != RefundStatus.UnderReview)
            {
                TempData["Error"] = "Only refund requests under review can be rejected.";
                return RedirectToAction(nameof(RefundRequests));
            }

            var previousStatus = refund.Status;
            refund.Status = RefundStatus.Rejected;
            refund.AdminRemarks = string.IsNullOrWhiteSpace(rejectionReason) ? null : rejectionReason.Trim();
            refund.ProcessedAt = DateTime.Now;
            refund.ReviewedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            refund.ReviewedByUserName = User.Identity?.Name;

            await _context.SaveChangesAsync();

            if (refund.Booking != null && !string.IsNullOrWhiteSpace(refund.Booking.ApplicationUserId))
            {
                await CreateNotificationAsync(
                    refund.Booking.ApplicationUserId,
                    "Refund Request Rejected",
                    string.IsNullOrWhiteSpace(rejectionReason) ? "Your refund request was rejected." : $"Your refund request was rejected. Reason: {rejectionReason}",
                    "/Payments/MyRefundRequests");
            }

            await LogActivityAsync(SystemActivityType.RefundRejected, $"Refund #{refund.Id} rejected by Owner.", refund.Id.ToString(), "RefundRequest", new { PreviousStatus = previousStatus, NewStatus = refund.Status, OwnerUserId = refund.ReviewedByUserId, OwnerName = refund.ReviewedByUserName, ReviewNotes = refund.AdminRemarks });
            await transaction.CommitAsync();
            TempData["Success"] = "Refund request rejected by Owner.";
            return RedirectToAction(nameof(RefundRequests));
        }
        private async Task<bool> IsSlotTakenByAnotherConfirmedBookingAsync(Booking booking)
        {
            return await _context.Bookings.AnyAsync(b =>
                b.Id != booking.Id &&
                b.Status == BookingStatus.Confirmed &&
                b.EventDate.Date == booking.EventDate.Date &&
                b.StartTime < booking.EndTime &&
                booking.StartTime < b.EndTime);
        }

        private async Task<string?> ValidateProofImageAsync(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return "Please upload a proof image.";

            if (file.Length > MaxProofImageSize)
                return "File is too large. Maximum allowed size is 5MB.";

            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();

            if (!AllowedExtensions.Contains(extension))
                return "Only JPG, JPEG, PNG, and WEBP files are allowed.";

            if (!AllowedContentTypes.Contains(file.ContentType.ToLowerInvariant()))
                return "Invalid file type. Please upload a valid image file.";

            if (!await HasValidImageSignatureAsync(file))
                return "The uploaded file does not appear to be a valid image.";

            return null;
        }

        private Task<bool> HasValidImageSignatureAsync(IFormFile file)
            => ImageUploadValidation.HasMatchingSignatureAsync(file);

        private async Task<List<SelectListItem>> GetRefundableBookingsAsync(string? appUserId)
        {
            if (string.IsNullOrWhiteSpace(appUserId))
            {
                return new List<SelectListItem>();
            }
            var ids=await GetRefundEligiblePaymentIdsAsync(appUserId);
            var payments=await _context.Payments.Include(p=>p.Booking)
                .Where(p=>ids.Contains(p.Id)).OrderByDescending(p=>p.UploadedAt).ToListAsync();
            return payments.Select(p=>new SelectListItem { Value=p.Id.ToString(), Text=$"BK-{p.Booking!.CreatedAt.Year}-{p.Booking.Id:D3} · {p.Booking.PackageName} · ₱{p.Amount:N2} · {RefundReasonLabel(p.Booking,p)}" }).ToList();
        }

        private async Task<List<int>> GetRefundEligiblePaymentIdsAsync(string? appUserId)
        {
            if(string.IsNullOrWhiteSpace(appUserId))return new();
            var payments=await _context.Payments.AsNoTracking().Include(p=>p.Booking)
                .Where(p=>p.Booking!=null&&p.Booking.ApplicationUserId==appUserId
                    &&p.Status==PaymentStatus.Verified
                    &&p.Booking.Status!=BookingStatus.Completed).ToListAsync();
            var alreadyRequested=await _context.RefundRequests.Where(r=>r.OriginalPaymentId.HasValue)
                .Select(r=>r.OriginalPaymentId!.Value).ToHashSetAsync();
            var eligible=new List<int>();
            foreach(var payment in payments) {
                if(alreadyRequested.Contains(payment.Id))continue;
                var booking=payment.Booking!;
                if(booking.RefundEligible&&booking.RefundEligibilityPaymentId==payment.Id) eligible.Add(payment.Id);
            }
            return eligible;
        }

        private static string RefundReasonLabel(Booking booking,Payment payment) => booking.RefundEligible&&booking.RefundEligibilityPaymentId==payment.Id
            ? booking.RefundEligibilityReason switch {"ClientCancellationWithin24Hours"=>"Client cancellation in 24-hour window","StaffApprovedCancellation"=>"Staff-approved cancellation","PaymentReceivedSlotUnavailable"=>"Payment received; slot unavailable",_=>"Eligible cancellation"}
            : "Payment received; requested slot became unavailable";

        private async Task<List<SelectListItem>> GetPayableBookingsAsync(string? appUserId)
        {
            if (string.IsNullOrWhiteSpace(appUserId)) return new();
            var candidates = await _context.Bookings.AsNoTracking()
                .Include(b => b.Service)
                .Where(b => b.ApplicationUserId == appUserId &&
                    (b.Status == BookingStatus.AwaitingDownpayment || b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.Completed))
                .OrderByDescending(b => b.CreatedAt).ToListAsync();
            var summaries = await _financialService.GetSummariesAsync(candidates.Select(b => b.Id));
            return candidates.Where(b => VenueLocationPolicy.CanOpenPayment(b, _venueDistanceService) && summaries.TryGetValue(b.Id, out var f) && f.RemainingBalance > 0 && f.TotalVerifiedPayments <= 0 && !f.HasPendingVerification && !f.HasAdditionalEvidenceRequired)
                .Select(b => new SelectListItem
                {
                    Value = b.Id.ToString(),
                    Text = $"BK-{b.CreatedAt.Year}-{b.Id:D3} - {(b.PackageName ?? b.Service?.Name ?? "Booking")} - Balance ₱{summaries[b.Id].RemainingBalance:N2}"
                }).ToList();
        }

        private async Task CreateNotificationAsync(string userId, string title, string message, string? link = null)
        {
            _context.Notifications.Add(new Notification
            {
                UserId = userId,
                Title = title,
                Message = message,
                Link = link,
                IsRead = false,
                CreatedAt = DateTime.Now
            });

            await _context.SaveChangesAsync();
        }
        private async Task<bool> HasPaidScheduleConflict(int currentBookingId, DateTime requestedStart, DateTime requestedEnd, Payment? paymentBeingConfirmed = null)
        {
            var occupied = PriorityScheduleOccupancy(paymentBeingConfirmed);
            return await BookingSchedulePolicy.Conflicts(occupied, currentBookingId, requestedStart, requestedEnd).AnyAsync();
        }

        // Must be called inside the caller's transaction; locks remain owned until commit/rollback.
        private async Task<bool> LockAndReloadScheduleAsync(Booking booking)
        {
            var date = booking.EventDate;
            var start = booking.StartTime;
            var end = booking.EndTime;
            var status = booking.Status;
            foreach (var day in BookingSchedulePolicy.LockDates(booking).Distinct().OrderBy(d => d))
                if (!(await _scheduleApplicationLock.AcquireAsync(day)).Acquired) return false;
            await _context.Entry(booking).ReloadAsync();
            return _context.Entry(booking).State != EntityState.Detached
                && booking.EventDate == date && booking.StartTime == start
                && booking.EndTime == end && booking.Status == status;
        }

        private async Task<string?> InsertionScheduleErrorAsync(Booking booking)
        {
            var occupied = BookingSchedulePolicy.ScheduleOccupancy(_context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking());
            if (await _context.BlockedDates.AnyAsync(d => d.Date.Date == booking.EventDate.Date)
                || await BookingSchedulePolicy.Conflicts(occupied, booking.Id, booking.StartTime, booking.EndTime).AnyAsync())
                return "The schedule is no longer available. Contact Staff before submitting payment.";
            var confirmed = await _context.Bookings.CountAsync(b => b.Id != booking.Id && b.Status == BookingStatus.Confirmed && b.EventDate.Date == booking.EventDate.Date);
            if (confirmed >= await DateBookingCapacity.EffectiveLimitAsync(_context, booking.EventDate))
                return "The date has reached its booking limit. Contact Staff before submitting payment.";
            var peers = await occupied.Where(b => b.Id != booking.Id && b.EventDate.Date == booking.EventDate.Date).ToListAsync();
            return BookingSchedulePolicy.InsertionTravelError(booking, peers, _venueDistanceService);
        }

        private async Task<string?> RemovalScheduleErrorAsync(Payment payment)
        {
            var booking = payment.Booking!;
            if (booking.Status == BookingStatus.Confirmed
                || (booking.Status == BookingStatus.Cancelled && (booking.CancellationSource == BookingCancellationPolicy.OwnerCancellationSource
                    || booking.CancellationSource == BookingSchedulePolicy.EarlierPaymentSecuredSlotSource))
                || await _context.Payments.AnyAsync(p => p.Id != payment.Id && p.BookingId == booking.Id
                    && (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Verified))) return null;
            var peers = await BookingSchedulePolicy.ScheduleOccupancy(_context.Bookings.AsNoTracking(), _context.Payments.AsNoTracking())
                .Where(b => b.Id != booking.Id && b.EventDate.Date == booking.EventDate.Date).ToListAsync();
            return BookingSchedulePolicy.RemovalTravelError(booking, peers, _venueDistanceService);
        }

        private IQueryable<Booking> PriorityScheduleOccupancy(Payment? paymentBeingConfirmed)
        {
            var usePriority = paymentBeingConfirmed != null;
            var uploadedAt = paymentBeingConfirmed?.UploadedAt ?? DateTime.MaxValue;
            var paymentId = paymentBeingConfirmed?.Id ?? int.MaxValue;

            // Existing first-upload priority resolves competing pending proofs. Confirmed
            // bookings always occupy the schedule, even without any payment record.
            var eligiblePayments = _context.Payments.AsNoTracking()
                .Where(p => p.Status == PaymentStatus.Verified
                    || (p.Status == PaymentStatus.Pending && (!usePriority
                        || p.UploadedAt < uploadedAt
                        || (p.UploadedAt == uploadedAt && p.Id < paymentId))));
            return BookingSchedulePolicy.ScheduleOccupancy(_context.Bookings.AsNoTracking(), eligiblePayments);
        }

        private Task<Booking?> FindEarlierSecuredSlotBookingAsync(Booking target,DateTime uploadedAtUtc) => _context.Bookings.AsNoTracking()
            .Where(other=>other.Id!=target.Id&&other.Status==BookingStatus.Confirmed
                &&target.StartTime<other.EndTime.AddHours(1)&&target.EndTime.AddHours(1)>other.StartTime)
            .Where(other=>_context.Payments.Any(p=>p.BookingId==other.Id&&p.Status==PaymentStatus.Verified
                &&p.InitialVerificationAtUtc!=null&&p.InitialVerificationAtUtc<uploadedAtUtc))
            .OrderBy(other=>other.Id).FirstOrDefaultAsync();
        private async Task<(string StoredPath, string PhysicalPath)> SavePrivateProofAsync(IFormFile file, string category)
        {
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            var root = Path.Combine(PrivateProofRoot(), category);
            Directory.CreateDirectory(root);
            var name = $"{Guid.NewGuid():N}{extension}";
            var fullPath = Path.Combine(root, name);
            try
            {
                await using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await file.CopyToAsync(stream);
                return ($"{category}/{name}", fullPath);
            }
            catch
            {
                // Never retain partial or invalid receipt bytes after a failed write.
                try { if (System.IO.File.Exists(fullPath)) System.IO.File.Delete(fullPath); }
                catch { /* Original failure remains authoritative; reconciliation can clean up stranded files. */ }
                throw;
            }
        }

        private Task<OcrVerification> AnalyzePaymentProofAsync(Payment payment, string fullPath, string purpose = OcrVerificationPurposes.PaymentProof)
        {
            return _ocrService.AnalyzeAsync(new OcrAnalysisRequest
            {
                PaymentId = payment.Id,
                VerificationPurpose = purpose,
                FilePath = fullPath,
                ExpectedAmount = payment.Amount,
                ExpectedPaymentMethod = payment.PaymentMethod,
                ExpectedReceiver = _configuration["OcrVerification:ExpectedReceiver"] ?? "Aries Magic",
                SubmittedAt = payment.UploadedAt
            });
        }

        private async Task AnalyzeRefundProofAsync(RefundRequest refund, string fullPath, string purpose)
        {
            var expected = purpose == OcrVerificationPurposes.RefundConfirmation ? refund.ApprovedAmount ?? refund.Amount : refund.OriginalPayment?.Amount ?? refund.Amount;
            var result = await _ocrService.AnalyzeAsync(new OcrAnalysisRequest
            {
                PaymentId = refund.OriginalPaymentId,
                RefundRequestId = refund.Id,
                VerificationPurpose = purpose,
                FilePath = fullPath,
                ExpectedAmount = expected,
                ExpectedPaymentMethod = refund.OriginalPayment?.PaymentMethod ?? "GCash",
                ExpectedReceiver = purpose == OcrVerificationPurposes.RefundConfirmation ? refund.GCashAccountName : (_configuration["OcrVerification:ExpectedReceiver"] ?? "Aries Magic"),
                SubmittedAt = DateTime.Now
            });
            if (purpose == OcrVerificationPurposes.RefundConfirmation) refund.RefundReferenceNumber ??= result.ExtractedReferenceNumber;
            _context.OcrVerifications.Add(result);
            await _context.SaveChangesAsync();
        }

        private async Task LogActivityAsync(SystemActivityType type, string description, string affectedId, string affectedType, object? metadata = null)
        {
            var uid = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "system";
            await _activityService.LogAsync(type, description, uid, User.Identity?.Name, affectedId, affectedType, metadata);
        }

        private async Task NotifyInternalReviewersAsync(string title, string message, string link)
        {
            var ids = new HashSet<string>();
            foreach (var role in new[] { "Owner" })
                foreach (var user in await _userManager.GetUsersInRoleAsync(role))
                    if (user.IsActive) ids.Add(user.Id);
            foreach (var id in ids)
                _context.Notifications.Add(new Notification { UserId = id, Title = title, Message = message, Link = link, IsRead = false, CreatedAt = DateTime.Now });
            await _context.SaveChangesAsync();
        }

        private string PrivateProofRoot()
        {
            var root = Path.GetFullPath(Path.Combine(
                _configuration["PrivateStorage:RootPath"] ?? Path.Combine(_environment.ContentRootPath, "App_Data"), "financial-proofs"));
            var publicRoot = Path.GetFullPath(_environment.WebRootPath).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Equals(publicRoot, StringComparison.OrdinalIgnoreCase)
                || root.StartsWith(publicRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Financial proof storage must be outside the public web root.");
            return root;
        }

        private string ResolvePrivateProofPath(string relativePath)
        {
            var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var root = PrivateProofRoot();
            var full = Path.GetFullPath(Path.Combine(root, normalized));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid proof path.");
            return full;
        }

        private IActionResult ServeFinancialProof(string storedPath)
        {
            string fullPath;
            if (storedPath.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase))
            {
                var relative = storedPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                var root = Path.GetFullPath(_environment.WebRootPath);
                fullPath = Path.GetFullPath(Path.Combine(root, relative));
                if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return Forbid();
            }
            else
            {
                fullPath = ResolvePrivateProofPath(storedPath);
            }
            if (!System.IO.File.Exists(fullPath)) return NotFound();
            var contentType = Path.GetExtension(fullPath).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };
            Response.Headers.CacheControl = "private, no-store, max-age=0";
            Response.Headers.Pragma = "no-cache";
            return PhysicalFile(fullPath, contentType, enableRangeProcessing: true);
        }

        private string GetFinancialProofPhysicalPath(string storedPath)
        {
            if(storedPath.StartsWith("/uploads/",StringComparison.OrdinalIgnoreCase)) {
                var relative=storedPath.TrimStart('/').Replace('/',Path.DirectorySeparatorChar);
                var root=Path.GetFullPath(_environment.WebRootPath);
                var full=Path.GetFullPath(Path.Combine(root,relative));
                if(!full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Invalid proof path.");
                return full;
            }
            return ResolvePrivateProofPath(storedPath);
        }

        private async Task NotifyAffectedClientsAboutLockedScheduleAsync(Booking paidBooking)
        {
            var affectedBookings = await _context.Bookings
                .Include(b => b.Client)
                .Where(b => b.Id != paidBooking.Id)
                .Where(b => b.Status == BookingStatus.AwaitingDownpayment)
                .Where(b =>
                    paidBooking.StartTime < b.EndTime.AddHours(1) &&
                    paidBooking.EndTime > b.StartTime)
                .ToListAsync();

            foreach (var affectedBooking in affectedBookings)
            {
                if (!string.IsNullOrWhiteSpace(affectedBooking.ApplicationUserId))
                {
                    _context.Notifications.Add(new Notification
                    {
                        UserId = affectedBooking.ApplicationUserId,
                        Title = "Schedule No Longer Available",
                        Message = $"Another client has already submitted payment for your selected schedule on {affectedBooking.EventDate:MMMM dd, yyyy}. Please choose another date and time.",
                        Link = "/Bookings/MyBookings",
                        IsRead = false,
                        CreatedAt = DateTime.Now
                    });
                }

                if (affectedBooking.Client != null &&
                    !string.IsNullOrWhiteSpace(affectedBooking.Client.Email))
                {
                    await _emailOutbox.EnqueueAsync(
                        $"schedule-locked:{paidBooking.Id}:{affectedBooking.Id}",
                        affectedBooking.Client.Email,
                        "Schedule No Longer Available",
                        $@"
                        <h2>Schedule No Longer Available</h2>
                        <p>Another client has already submitted payment for your selected schedule.</p>
                        <p><strong>Event Date:</strong> {affectedBooking.EventDate:MMMM dd, yyyy}</p>
                        <p><strong>Time:</strong> {affectedBooking.StartTime:hh:mm tt} - {affectedBooking.EndTime:hh:mm tt}</p>
                        <p>Please choose another available date and time or contact support for assistance.</p>");
                }
            }

            await _context.SaveChangesAsync();
        }
    }
}
