using System;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Computes diurnal solar irradiance based on Dereth time (7620 ticks/seconds per day)
    /// and atmospheric/weather attenuation.
    /// </summary>
    public static class DerethSolarModel
    {
        public const float PeakNoonWatts = 50000.0f; // 50 kW nominal peak
        public const double DayLengthSeconds = 7620.0; // Dereth day length

        public static float GetDerethHour(double portalYearTicks)
        {
            var dayTicks = portalYearTicks % DayLengthSeconds;
            if (dayTicks < 0) dayTicks += DayLengthSeconds;
            return (float)((dayTicks / DayLengthSeconds) * 24.0);
        }

        public static float CalculatePower(float derethHour, float weatherMultiplier = 1.0f)
        {
            // hour: 0.0 to 24.0. Noon is 12.0. Night is 18.0 to 6.0.
            if (derethHour < 6.0f || derethHour > 18.0f)
                return 0.0f; // Night time

            // Normalized solar pitch curve: sin((hour - 6) / 12 * PI)
            float sunPitch = (float)Math.Sin((derethHour - 6.0f) / 12.0f * Math.PI);
            if (sunPitch < 0.0f) sunPitch = 0.0f;

            return PeakNoonWatts * sunPitch * Math.Clamp(weatherMultiplier, 0.0f, 1.0f);
        }

        public static float GetSunPitchRad(float derethHour)
        {
            if (derethHour < 6.0f || derethHour > 18.0f)
                return 0.0f;

            return (float)((derethHour - 6.0f) / 12.0f * Math.PI);
        }
    }
}
