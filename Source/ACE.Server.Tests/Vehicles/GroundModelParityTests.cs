using System;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Server.Vehicles;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class GroundModelParityTests
    {
        static JsonElement root;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Vehicles", "ground-golden.json");
            if (!File.Exists(path))
                path = "/home/wbterminal/ace-server/Source/ACE.Server.Tests/Vehicles/ground-golden.json";
            if (!File.Exists(path))
                path = "/home/wbterminal/WorldBuilder-ACME-Edition/external/holtburger/apps/holtburger-web/docs/vehicles-2026-11-01/ground/ground-golden.json";

            root = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        }

        static double D(JsonElement o, string k) => o.GetProperty(k).GetDouble();

        static GroundParams Params()
        {
            var p = root.GetProperty("params");
            return new GroundParams
            {
                Wheelbase = D(p, "wheelbase"),
                TrackWidth = D(p, "trackWidth"),
                WheelRadius = D(p, "wheelRadius"),
                MaxSteerRad = D(p, "maxSteerRad"),
                MinSteerRad = D(p, "minSteerRad"),
                SteerSlewRateLow = D(p, "steerSlewRateLow"),
                SteerSlewRateHigh = D(p, "steerSlewRateHigh"),
                SteerSpeedLow = D(p, "steerSpeedLow"),
                SteerSpeedHigh = D(p, "steerSpeedHigh"),
                TurnRadiusMin = D(p, "turnRadiusMin"),
                VMaxRoad = D(p, "vMaxRoad"),
                VReverseMax = D(p, "vReverseMax"),
                LaunchAccel = D(p, "launchAccel"),
                NormalBrake = D(p, "normalBrake"),
                HandbrakeDecel = D(p, "handbrakeDecel"),
                LowRangeTorqueMul = D(p, "lowRangeTorqueMul"),
                LowRangeSpeedCap = D(p, "lowRangeSpeedCap"),
                ClimbLimitCos = D(p, "climbLimitCos"),
                FloorZ = D(p, "floorZ"),
                FordDepthMax = D(p, "fordDepthMax"),
                CoastLinear = D(p, "coastLinear"),
                CoastQuad = D(p, "coastQuad"),
                TreeGlanceThreshold = D(p, "treeGlanceThreshold"),
                TreeGlanceScrub = D(p, "treeGlanceScrub"),
                TreeYawNudge = D(p, "treeYawNudge"),
            };
        }

        static GroundState State(JsonElement s) => new GroundState
        {
            X = D(s, "x"), Y = D(s, "y"), Z = D(s, "z"),
            Heading = D(s, "heading"), Pitch = D(s, "pitch"),
            Bank = s.TryGetProperty("roll", out var r) ? r.GetDouble() : (s.TryGetProperty("bank", out var b) ? b.GetDouble() : 0.0),
            Speed = D(s, "speed"), SteerAngle = D(s, "steerAngle"),
            Mode = s.GetProperty("mode").GetInt32(),
            SurfaceFamily = s.TryGetProperty("surfaceFamily", out var sf) ? (byte)sf.GetInt32() : (byte)0,
            GroundFlags = s.TryGetProperty("groundFlags", out var gf) ? (byte)gf.GetInt32() : (byte)0,
        };

        static GroundOracle GetOracle(string seqName) => seqName switch
        {
            "road-sprint" => (x, y, z) => new TerrainSample
            {
                Z = 40.0, Nx = 0, Ny = 0, Nz = 1, Surface = GroundModel.Surfaces[0], WaterDepth = 0, IsBridge = false
            },
            "low-speed-turn" => (x, y, z) => new TerrainSample
            {
                Z = 40.0, Nx = 0, Ny = 0, Nz = 1, Surface = GroundModel.Surfaces[0], WaterDepth = 0, IsBridge = false
            },
            "hill-climb" => (x, y, z) =>
            {
                const double Y0 = 3190.25;
                const double slopeRad = 35.0 * Math.PI / 180.0;
                return new TerrainSample
                {
                    Z = 40.0 + (y - Y0) * Math.Tan(slopeRad),
                    Nx = 0,
                    Ny = -Math.Sin(slopeRad),
                    Nz = Math.Cos(slopeRad),
                    Surface = GroundModel.Surfaces[2], // Grass
                    WaterDepth = 0,
                    IsBridge = false
                };
            },
            "water-ford" => (x, y, z) => new TerrainSample
            {
                Z = 39.5, Nx = 0, Ny = 0, Nz = 1, Surface = GroundModel.Surfaces[7], WaterDepth = 0.5, IsBridge = false
            },
            "cliff-deflection" => (x, y, z) => new TerrainSample
            {
                Z = 40.0,
                Nx = -0.6123724,
                Ny = -0.6123724,
                Nz = 0.5,
                Surface = GroundModel.Surfaces[8], // Rock
                WaterDepth = 0,
                IsBridge = false
            },
            _ => throw new ArgumentException($"Unknown sequence: {seqName}")
        };

        [TestMethod]
        public void GroundTrajectoriesWithin1mmAcrossAllSequences()
        {
            var p = Params();
            var dt = D(root, "dt");
            Assert.AreEqual(GroundModel.Dt, dt, 1e-12, "step length");
            var worst = 0.0;

            foreach (var seq in root.GetProperty("sequences").EnumerateArray())
            {
                var name = seq.GetProperty("name").GetString();
                var s = State(seq.GetProperty("initial"));
                var oracle = GetOracle(name);
                var checkpoints = seq.GetProperty("checkpoints");
                var ci = 0;
                var step = 0;

                foreach (var fr in seq.GetProperty("frames").EnumerateArray())
                {
                    var frame = new VehicleInputFrame
                    {
                        Throttle = (byte)fr[0].GetInt32(),
                        Pitch = (sbyte)fr[1].GetInt32(),
                        Roll = (sbyte)fr[2].GetInt32(),
                        Yaw = (sbyte)fr[3].GetInt32(),
                        Buttons = (byte)fr[4].GetInt32(),
                    };
                    var u = GroundInput.FromFrame(frame);
                    GroundModel.Step(ref s, in u, p, oracle, dt);
                    step++;

                    if (ci < checkpoints.GetArrayLength() && checkpoints[ci].GetProperty("step").GetInt32() == step)
                    {
                        var want = State(checkpoints[ci].GetProperty("state"));
                        var dist = Math.Sqrt((s.X - want.X) * (s.X - want.X) + (s.Y - want.Y) * (s.Y - want.Y) + (s.Z - want.Z) * (s.Z - want.Z));
                        worst = Math.Max(worst, dist);

                        Assert.IsTrue(dist < 0.001, $"{name} step {step}: position off by {dist:F6} m (limit 0.001 m)");
                        Assert.AreEqual(want.Mode, s.Mode, $"{name} step {step}: mode");
                        Assert.AreEqual(want.Speed, s.Speed, 1e-4, $"{name} step {step}: speed");
                        Assert.AreEqual(0.0, Math.IEEERemainder(s.Heading - want.Heading, 2 * Math.PI), 1e-4, $"{name} step {step}: heading");
                        Assert.AreEqual(want.Pitch, s.Pitch, 1e-4, $"{name} step {step}: pitch");
                        Assert.AreEqual(want.SteerAngle, s.SteerAngle, 1e-4, $"{name} step {step}: steerAngle");
                        Assert.AreEqual(want.SurfaceFamily, s.SurfaceFamily, $"{name} step {step}: surfaceFamily");
                        Assert.AreEqual(want.GroundFlags, s.GroundFlags, $"{name} step {step}: groundFlags");
                        ci++;
                    }
                }
                Assert.AreEqual(checkpoints.GetArrayLength(), ci, $"{name}: every checkpoint compared");
            }
            Console.WriteLine($"worst ground checkpoint distance C# vs JS: {worst:E3} m");
        }

        [TestMethod]
        public void TreeDeflection_SeparatingMotion_AllowsCleanEscape()
        {
            var p = Params();
            var s = new GroundState
            {
                X = 100.0, Y = 100.8, Z = 40.0,
                Heading = 0.0, Pitch = 0.0, Bank = 0.0,
                Speed = 10.0, SteerAngle = 0.0, Mode = 6
            };
            GroundOracle oracle = (x, y, z) => new TerrainSample
            {
                Z = 40.0, Nx = 0, Ny = 0, Nz = 1,
                Surface = GroundModel.Surfaces[0],
                WaterDepth = 0, IsBridge = false,
                HasObstacle = true, ObstacleNx = 0.0, ObstacleNy = 1.0, ObstacleNudgeSign = 0.0
            };
            var u = new GroundInput { Throttle = 1.0, Steer = 0.0 };
            for (var i = 0; i < 10; i++)
            {
                GroundModel.Step(ref s, in u, p, oracle, 1.0 / 30.0);
            }
            Assert.IsTrue(s.Speed > 10.0, "Speed must increase as vehicle drives cleanly away from tree obstacle");
            Assert.IsTrue(s.Y > 101.0, "Vehicle must advance forward away from obstacle");
        }

        [TestMethod]
        public void TreeDeflection_ReversingAway_AllowsCleanExtraction()
        {
            var p = Params();
            var s = new GroundState
            {
                X = 100.0, Y = 99.2, Z = 40.0,
                Heading = 0.0, Pitch = 0.0, Bank = 0.0,
                Speed = -5.0, SteerAngle = 0.0, Mode = 6
            };
            GroundOracle oracle = (x, y, z) => new TerrainSample
            {
                Z = 40.0, Nx = 0, Ny = 0, Nz = 1,
                Surface = GroundModel.Surfaces[0],
                WaterDepth = 0, IsBridge = false,
                HasObstacle = true, ObstacleNx = 0.0, ObstacleNy = -1.0, ObstacleNudgeSign = 0.0
            };
            var u = new GroundInput { Throttle = -1.0, Steer = 0.0 };
            for (var i = 0; i < 10; i++)
            {
                GroundModel.Step(ref s, in u, p, oracle, 1.0 / 30.0);
            }
            Assert.IsTrue(s.Speed < -5.0, "Speed must increase in reverse as vehicle backs away from tree obstacle");
            Assert.IsTrue(s.Y < 99.0, "Vehicle must advance backward away from obstacle");
        }
    }
}
