namespace AriesMagicAppointmentSystem.Models
{
    public static class BookingStatus
    {
        public const string Pending = "Pending";
        public const string AwaitingDownpayment = "AwaitingDownpayment";
        public const string AwaitingVerification = "AwaitingVerification";
        public const string Confirmed = "Confirmed";
        public const string Completed = "Completed";
        public const string Declined = "Declined";
        public const string Cancelled = "Cancelled";
        public const string Expired = "Expired";
        public static IReadOnlyList<string> Terminal { get; } = Array.AsReadOnly(new[] { Completed, Cancelled, Expired, Declined });

        public const string PaymentSubmitted = "Payment Submitted";
    }
}