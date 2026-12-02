namespace AriesMagicAppointmentSystem.Services
{
    public class VenueDistanceOptions
    {
        public string BaseLocationName { get; set; } = "STI College Ortigas-Cainta";
        public double BaseLatitude { get; set; }
        public double BaseLongitude { get; set; }

        // The precise Haversine distance is retained for display. Its ceiling selects the fee bracket.
        public int FreeServiceMaximumKm { get; set; } = 25;
        public int FirstManualReviewMaximumKm { get; set; } = 50;
        public int SecondManualReviewMaximumKm { get; set; } = 70;
        public int ThirdManualReviewMaximumKm { get; set; } = 99;
        public int NotServiceableFromKm { get; set; } = 100;
        public double EstimatedTravelSpeedKph { get; set; } = 30;
    }
}