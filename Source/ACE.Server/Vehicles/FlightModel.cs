using System;

namespace ACE.Server.Vehicles
{
    /// <summary>Vehicle modes (wire: VehicleState.Mode).</summary>
    public static class VehicleMode
    {
        public const int Parked = 0;
        public const int Takeoff = 1;
        public const int Flight = 2;
        public const int Landing = 3;
        public const int Crashed = 4;
        public const int Derelict = 5;
        public const int Driving = 6;

        public static string Name(int m) => m switch
        {
            Parked => "Parked", Takeoff => "Takeoff", Flight => "Flight", Landing => "Landing",
            Crashed => "Crashed", Derelict => "Derelict", Driving => "Driving", _ => $"?{m}",
        };
    }

    /// <summary>Flight state in AC world metres (X = landblockX * 192 + local x, Y likewise; Z up).</summary>
    public struct FlightState
    {
        public double X, Y, Z;
        /// <summary>Compass radians [0, 2π): 0 = north (+Y), π/2 = east (+X).</summary>
        public double Heading;
        /// <summary>Nose up positive.</summary>
        public double Pitch;
        /// <summary>Right wing down positive.</summary>
        public double Bank;
        public double Speed;
        public int Mode;
    }

    /// <summary>One step of pilot input, dequantized exactly as the client predictor does.</summary>
    public struct FlightInput
    {
        public double Throttle; // [0, 1]
        public double Pitch, Roll, Yaw; // [-1, 1]
        public bool Boost, Land, Fire;

        public static FlightInput FromFrame(in VehicleInputFrame f) => new FlightInput
        {
            Throttle = f.Throttle / 255.0,
            Pitch = VehicleInputFrame.Stick(f.Pitch),
            Roll = VehicleInputFrame.Stick(f.Roll),
            Yaw = VehicleInputFrame.Stick(f.Yaw),
            Boost = (f.Buttons & VehicleInputFrame.ButtonBoost) != 0,
            Fire = (f.Buttons & VehicleInputFrame.ButtonFire) != 0,
            Land = (f.Buttons & VehicleInputFrame.ButtonLand) != 0,
        };

        /// <summary>No pilot (derelict / autopilot): idle throttle, nose slightly down, wings level.</summary>
        public static readonly FlightInput Derelict = new FlightInput { Throttle = 0, Pitch = -0.5 };
    }

    /// <summary>
    /// Movement numbers as doubles, taken from the f32 profile fields the clients receive, so the server and the
    /// client predictor integrate with bit-identical constants.
    /// </summary>
    public sealed class FlightParams
    {
        public double VMin, VCruise, VMax, Accel, Decel, MaxBank, RollRate, MaxPitch, PitchRate, YawRate;
        public double ClimbMax, SinkMax, FloorAgl, CeilingAgl, TakeoffClimb, LandingSpeed;

        public static FlightParams FromProfile(VehicleProfile p) => new FlightParams
        {
            VMin = p.VMin, VCruise = p.VCruise, VMax = p.VMax, Accel = p.Accel, Decel = p.Decel,
            MaxBank = p.MaxBank, RollRate = p.RollRate, MaxPitch = p.MaxPitch, PitchRate = p.PitchRate, YawRate = p.YawRate,
            ClimbMax = p.ClimbMax, SinkMax = p.SinkMax, FloorAgl = p.FloorAgl, CeilingAgl = p.CeilingAgl,
            TakeoffClimb = p.TakeoffClimb, LandingSpeed = p.LandingSpeed,
        };
    }

    /// <summary>
    /// The Air locomotion model, v1 (DESIGN.md §4.4) — arcade, deterministic, double precision.
    ///
    /// SPECIFIED ONCE, IMPLEMENTED TWICE: this file (authoritative, server) and holtburger
    /// apps/holtburger-web/scene3d/vehicle/flight_model.js (the pilot's predictor). Keep the operation ORDER identical;
    /// the golden-trajectory test (ACE.Server.Tests/Vehicles + tests/vehicle_flight.test.mjs) holds them within 1 mm
    /// after 30 s. `ground(x, y)` returns the retail terrain height or NaN when unknown (then no clamps apply).
    /// </summary>
    public static class FlightModel
    {
        public const double Gravity = 9.8;
        public const int SimHz = 30;
        public const double Dt = 1.0 / SimHz;
        /// <summary>Parked → Takeoff when the throttle is at least this.</summary>
        public const double TakeoffThrottle = 0.25;
        /// <summary>Coordinated-turn speed floor (avoids g·tanφ/v blowing up at low speed).</summary>
        public const double MinTurnSpeed = 10.0;
        /// <summary>Flight → Landing once the speed is within this of LandingSpeed (with Land held).</summary>
        public const double LandingSpeedSlack = 0.5;
        public const double WorldMin = 0.5;
        public const double WorldXMin = 0.5;
        public const double WorldXMax = 255.0 * 192.0 - 0.5; // 48,959.5 m (Dereth East edge)
        public const double WorldYMin = 0.5;
        public const double WorldYMax = (359.0 + 255.0) * 192.0 - 0.5; // 117,887.5 m (Dericost North edge)
        public const double WorldMax = WorldXMax; // Backward compatibility
        const double TwoPi = 2.0 * Math.PI;

        public static double MoveToward(double cur, double target, double maxDelta)
        {
            var d = target - cur;
            if (d > maxDelta) d = maxDelta;
            else if (d < -maxDelta) d = -maxDelta;
            return cur + d;
        }

        public static double WrapHeading(double h) => h - TwoPi * Math.Floor(h / TwoPi);

        static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);

        /// <summary>Advance one fixed step. `vCap` is the speed cap in force (profile cap, lowered by back-pressure).</summary>
        public static void Step(ref FlightState s, in FlightInput u, FlightParams p, double vCap, Func<double, double, double> ground, double dt = Dt)
        {
            switch (s.Mode)
            {
                case VehicleMode.Parked:
                {
                    s.Speed = 0.0;
                    s.Pitch = 0.0;
                    s.Bank = 0.0;
                    s.Heading = WrapHeading(s.Heading + u.Yaw * p.YawRate * dt);
                    var g = ground(s.X, s.Y);
                    if (!double.IsNaN(g)) s.Z = g;
                    if (u.Throttle >= TakeoffThrottle && !u.Land)
                        s.Mode = VehicleMode.Takeoff;
                    return;
                }
                case VehicleMode.Takeoff:
                {
                    s.Speed = 0.0;
                    s.Bank = MoveToward(s.Bank, 0.0, p.RollRate * dt);
                    s.Pitch = MoveToward(s.Pitch, 0.0, p.PitchRate * dt);
                    s.Heading = WrapHeading(s.Heading + u.Yaw * p.YawRate * dt);
                    s.Z = s.Z + p.TakeoffClimb * dt;
                    var g = ground(s.X, s.Y);
                    if (double.IsNaN(g) || s.Z >= g + p.FloorAgl)
                    {
                        if (!double.IsNaN(g)) s.Z = g + p.FloorAgl;
                        s.Mode = VehicleMode.Flight;
                        s.Speed = Math.Min(p.VMin, vCap);
                    }
                    return;
                }
                case VehicleMode.Flight:
                case VehicleMode.Derelict:
                {
                    var derelict = s.Mode == VehicleMode.Derelict;
                    // 1. speed toward the throttle target (Land: LandingSpeed; Boost: VMax), capped
                    double target;
                    if (u.Land) target = p.LandingSpeed;
                    else if (u.Boost) target = p.VMax;
                    else target = p.VMin + Clamp(u.Throttle, 0.0, 1.0) * (p.VCruise - p.VMin);
                    if (target > vCap) target = vCap;
                    s.Speed = MoveToward(s.Speed, target, (target > s.Speed ? p.Accel : p.Decel) * dt);
                    // 2. attitude toward the sticks at the rate limits
                    s.Bank = MoveToward(s.Bank, Clamp(u.Roll, -1.0, 1.0) * p.MaxBank, p.RollRate * dt);
                    s.Pitch = MoveToward(s.Pitch, Clamp(u.Pitch, -1.0, 1.0) * p.MaxPitch, p.PitchRate * dt);
                    // 3. coordinated turn + rudder
                    var psiDot = Gravity * Math.Tan(s.Bank) / Math.Max(s.Speed, MinTurnSpeed) + Clamp(u.Yaw, -1.0, 1.0) * p.YawRate;
                    s.Heading = WrapHeading(s.Heading + psiDot * dt);
                    // 4. velocity
                    var w = Clamp(s.Speed * Math.Sin(s.Pitch), -p.SinkMax, p.ClimbMax);
                    var h = s.Speed * Math.Cos(s.Pitch);
                    // 5. integrate, then the envelope
                    var nx = Clamp(s.X + h * Math.Sin(s.Heading) * dt, WorldXMin, WorldXMax);
                    var ny = Clamp(s.Y + h * Math.Cos(s.Heading) * dt, WorldYMin, WorldYMax);
                    var nz = s.Z + w * dt;
                    var g = ground(nx, ny);
                    if (!double.IsNaN(g))
                    {
                        if (derelict)
                        {
                            if (nz <= g)
                            {
                                nz = g;
                                s.Mode = VehicleMode.Crashed;
                                s.Speed = 0.0;
                            }
                        }
                        else if (nz < g + p.FloorAgl)
                            nz = g + p.FloorAgl;
                        if (nz > g + p.CeilingAgl)
                            nz = g + p.CeilingAgl;
                    }
                    s.X = nx;
                    s.Y = ny;
                    s.Z = nz;
                    if (s.Mode == VehicleMode.Flight && u.Land && s.Speed <= p.LandingSpeed + LandingSpeedSlack)
                        s.Mode = VehicleMode.Landing;
                    return;
                }
                case VehicleMode.Landing:
                {
                    s.Bank = MoveToward(s.Bank, 0.0, p.RollRate * dt);
                    s.Pitch = MoveToward(s.Pitch, 0.0, p.PitchRate * dt);
                    s.Speed = MoveToward(s.Speed, 0.0, p.Decel * dt);
                    s.Heading = WrapHeading(s.Heading + Clamp(u.Yaw, -1.0, 1.0) * p.YawRate * dt);
                    var nx = Clamp(s.X + s.Speed * Math.Sin(s.Heading) * dt, WorldXMin, WorldXMax);
                    var ny = Clamp(s.Y + s.Speed * Math.Cos(s.Heading) * dt, WorldYMin, WorldYMax);
                    var nz = s.Z - p.TakeoffClimb * dt;
                    var g = ground(nx, ny);
                    if (!double.IsNaN(g) && nz <= g)
                    {
                        nz = g;
                        s.Mode = VehicleMode.Parked;
                        s.Speed = 0.0;
                        s.Pitch = 0.0;
                        s.Bank = 0.0;
                    }
                    s.X = nx;
                    s.Y = ny;
                    s.Z = nz;
                    return;
                }
                default:
                    // Crashed: inert
                    s.Speed = 0.0;
                    return;
            }
        }

        /// <summary>World velocity (m/s) of a state, for dead reckoning in UpdatePosition and for bolts.</summary>
        public static (double vx, double vy, double vz) Velocity(in FlightState s, FlightParams p)
        {
            switch (s.Mode)
            {
                case VehicleMode.Takeoff:
                    return (0, 0, p.TakeoffClimb);
                case VehicleMode.Landing:
                    return (s.Speed * Math.Sin(s.Heading), s.Speed * Math.Cos(s.Heading), -p.TakeoffClimb);
                case VehicleMode.Flight:
                case VehicleMode.Derelict:
                {
                    var w = Clamp(s.Speed * Math.Sin(s.Pitch), -p.SinkMax, p.ClimbMax);
                    var h = s.Speed * Math.Cos(s.Pitch);
                    return (h * Math.Sin(s.Heading), h * Math.Cos(s.Heading), w);
                }
                default:
                    return (0, 0, 0);
            }
        }
    }
}
