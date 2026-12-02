using Microsoft.Extensions.Options;

namespace AriesMagicAppointmentSystem.Services
{
    public class VenueDistanceService : IVenueDistanceService
    {
        private const double EarthRadiusKm = 6371.0088;
        private const double BoundaryEpsilonKm = 0.000000001d;
        private readonly VenueDistanceOptions _options;

        public VenueDistanceService(IOptions<VenueDistanceOptions> options)
        {
            _options = options.Value;
        }

        public bool IsValidCoordinate(double latitude, double longitude)
            => double.IsFinite(latitude) && double.IsFinite(longitude)
               && latitude >= -90 && latitude <= 90
               && longitude >= -180 && longitude <= 180;

        public VenueDistanceResult Calculate(double latitude, double longitude)
            => Calculate(_options.BaseLatitude, _options.BaseLongitude, latitude, longitude);

        public VenueDistanceResult Calculate(double originLatitude, double originLongitude, double destinationLatitude, double destinationLongitude)
        {
            if (!IsValidCoordinate(destinationLatitude, destinationLongitude))
                throw new ArgumentOutOfRangeException(nameof(destinationLatitude), "The venue coordinates are invalid.");
            if (!IsValidCoordinate(originLatitude, originLongitude))
                throw new ArgumentOutOfRangeException(nameof(originLatitude), "The starting coordinates are invalid.");
            if (!double.IsFinite(_options.EstimatedTravelSpeedKph) || _options.EstimatedTravelSpeedKph <= 0)
                throw new InvalidOperationException("The estimated travel speed must be greater than zero.");
            if (_options.FreeServiceMaximumKm < 0
                || _options.FirstManualReviewMaximumKm <= _options.FreeServiceMaximumKm
                || _options.SecondManualReviewMaximumKm <= _options.FirstManualReviewMaximumKm
                || _options.ThirdManualReviewMaximumKm <= _options.SecondManualReviewMaximumKm
                || _options.NotServiceableFromKm != _options.ThirdManualReviewMaximumKm + 1)
            {
                throw new InvalidOperationException("Venue distance brackets must be strictly ascending and the not-serviceable threshold must immediately follow the final fee bracket.");
            }

            var distanceKm = HaversineKm(originLatitude, originLongitude, destinationLatitude, destinationLongitude);
            var roundedDistance = Math.Round(distanceKm, 2, MidpointRounding.AwayFromZero);
            // Subtract only a microscopic epsilon to neutralize floating-point noise at exact integer boundaries.
            var bracketDistanceKm = (int)Math.Ceiling(distanceKm - BoundaryEpsilonKm);
            var estimatedTravelTimeMinutes = (int)Math.Ceiling(distanceKm / _options.EstimatedTravelSpeedKph * 60d);
            var maximum = (double)_options.ThirdManualReviewMaximumKm;
            var common = new
            {
                DistanceKm = roundedDistance,
                MaximumServiceDistanceKm = maximum,
                EstimatedTravelTimeMinutes = estimatedTravelTimeMinutes,
                OriginLatitude = originLatitude,
                OriginLongitude = originLongitude,
                StartingPointName = _options.BaseLocationName
            };

            if (bracketDistanceKm >= _options.NotServiceableFromKm)
            {
                return new VenueDistanceResult
                {
                    DistanceKm = common.DistanceKm,
                    TravelFee = 0m,
                    ServiceZone = "Zone D",
                    IsServiceable = false,
                    RequiresManualReview = false,
                    MaximumServiceDistanceKm = common.MaximumServiceDistanceKm,
                    EstimatedTravelTimeMinutes = common.EstimatedTravelTimeMinutes,
                    OriginLatitude = common.OriginLatitude,
                    OriginLongitude = common.OriginLongitude,
                    StartingPointName = common.StartingPointName,
                    ServiceabilityReason = $"Sorry, your selected event location is outside our maximum serviceable distance of {_options.ThirdManualReviewMaximumKm} km."
                };
            }

            if (bracketDistanceKm <= _options.FreeServiceMaximumKm)
            {
                return new VenueDistanceResult
                {
                    DistanceKm = common.DistanceKm,
                    TravelFee = 0m,
                    ServiceZone = "Zone A",
                    IsServiceable = true,
                    RequiresManualReview = false,
                    MaximumServiceDistanceKm = common.MaximumServiceDistanceKm,
                    EstimatedTravelTimeMinutes = common.EstimatedTravelTimeMinutes,
                    OriginLatitude = common.OriginLatitude,
                    OriginLongitude = common.OriginLongitude,
                    StartingPointName = common.StartingPointName,
                    ServiceabilityReason = $"Your selected event location is within our {_options.FreeServiceMaximumKm} km free travel area. No additional travel fee is required."
                };
            }

            if (bracketDistanceKm <= _options.FirstManualReviewMaximumKm)
                return CalculatedFeeResult(common.DistanceKm, 500m, "Zone B", common.MaximumServiceDistanceKm,
                    common.EstimatedTravelTimeMinutes, common.OriginLatitude, common.OriginLongitude, common.StartingPointName);

            if (bracketDistanceKm <= _options.SecondManualReviewMaximumKm)
                return CalculatedFeeResult(common.DistanceKm, 700m, "Zone C", common.MaximumServiceDistanceKm,
                    common.EstimatedTravelTimeMinutes, common.OriginLatitude, common.OriginLongitude, common.StartingPointName);

            // Keep Zone D reserved for outside-coverage compatibility with existing consumers.
            return CalculatedFeeResult(common.DistanceKm, 1000m, "Zone C - Extended", common.MaximumServiceDistanceKm,
                common.EstimatedTravelTimeMinutes, common.OriginLatitude, common.OriginLongitude, common.StartingPointName);
        }

        private static VenueDistanceResult CalculatedFeeResult(double distanceKm, decimal fee, string zone,
            double maximum, int estimatedMinutes, double originLatitude, double originLongitude, string startingPointName)
            => new()
            {
                DistanceKm = distanceKm,
                TravelFee = fee,
                ServiceZone = zone,
                IsServiceable = true,
                RequiresManualReview = false,
                MaximumServiceDistanceKm = maximum,
                EstimatedTravelTimeMinutes = estimatedMinutes,
                OriginLatitude = originLatitude,
                OriginLongitude = originLongitude,
                StartingPointName = startingPointName,
                ServiceabilityReason = "Your selected event location is within the service area. The fixed travel fee has been calculated automatically."
            };

        private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
        {
            static double ToRadians(double value) => value * Math.PI / 180d;
            var dLat = ToRadians(lat2 - lat1);
            var dLon = ToRadians(lon2 - lon1);
            var a = Math.Sin(dLat / 2d) * Math.Sin(dLat / 2d)
                    + Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2))
                    * Math.Sin(dLon / 2d) * Math.Sin(dLon / 2d);
            a = Math.Clamp(a, 0d, 1d);
            var c = 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
            return EarthRadiusKm * c;
        }
    }
}
