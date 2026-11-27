using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.AirDefense
{
    public static class AirDefenseManager
    {
        public const float MaxDetectionRangeM = 32187.0f; // 20 statute miles
        public const float MaxCeilingAglM = 1550.0f;      // 1,550 m AGL
        public const float MinFloorAglM = 8.0f;           // 8 m AGL
        public const double SweepIntervalSeconds = 1.0;   // 1 Hz

        private static readonly ConcurrentDictionary<uint, RadarStation> stations = new ConcurrentDictionary<uint, RadarStation>();
        private static double _stateBroadcastTimer = 0.0;

        public static IReadOnlyCollection<RadarStation> Stations => (IReadOnlyCollection<RadarStation>)stations.Values;

        public static void RegisterStation(RadarStation station)
        {
            if (station != null)
            {
                stations[station.Guid.Full] = station;
                if (station.Sensor != null)
                    AirDefenseRegistry.RegisterSensor(station.Sensor);
            }
        }

        public static void UnregisterStation(uint stationGuid)
        {
            if (stations.TryRemove(stationGuid, out var station))
            {
                if (station?.Sensor != null)
                    AirDefenseRegistry.UnregisterSensor(station.Sensor.SensorGuid);
            }
            else
            {
                AirDefenseRegistry.UnregisterSensor(stationGuid);
            }
        }

        public static void ClearStations()
        {
            stations.Clear();
            AirDefenseRegistry.Clear();
            _stateBroadcastTimer = 0.0;
        }

        public static bool IsTargetDetected(
            Vector3 radarPos,
            Vehicle target,
            out float rangeM,
            out float aglM,
            out float bearingRad,
            Func<float, float, float> terrainLookup = null)
        {
            rangeM = 0f;
            aglM = 0f;
            bearingRad = 0f;

            if (target == null || target.IsDestroyed)
                return false;

            // 1. Locomotion filter: airborne aircraft only (Locomotion == 1)
            if (target.Profile == null || target.Profile.Locomotion != VehicleLocomotion.Air)
                return false;

            // 2. Horizontal range gate (<= 32,187m)
            var dx = (float)(target.State.X - radarPos.X);
            var dy = (float)(target.State.Y - radarPos.Y);
            rangeM = MathF.Sqrt(dx * dx + dy * dy);
            if (rangeM > MaxDetectionRangeM)
                return false;

            // 3. Altitude AGL gate (8m <= AGL <= 1,550m)
            var groundZ = terrainLookup != null
                ? terrainLookup((float)target.State.X, (float)target.State.Y)
                : (float)VehicleTerrain.Ground(target.State.X, target.State.Y);

            if (float.IsNaN(groundZ))
                return false;

            aglM = (float)(target.State.Z - groundZ);
            if (aglM < MinFloorAglM || aglM > MaxCeilingAglM)
                return false;

            // 4. Relative bearing calculation normalized to [0, 2*PI)
            bearingRad = MathF.Atan2(dx, dy);
            if (bearingRad < 0.0f)
                bearingRad += 2.0f * MathF.PI;

            // 5. 3D Terrain Line-of-Sight with planetary curvature drop
            if (!VehicleTerrain.RadarLosClear(
                radarPos.X, radarPos.Y, radarPos.Z,
                target.State.X, target.State.Y, target.State.Z,
                mastHeight: RadarStation.MastHeightM,
                targetBeaconHeight: RadarStation.TargetBeaconHeightM,
                stepM: VehicleTerrain.DefaultRaymarchStepM,
                terrainLookup: terrainLookup))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Pure evaluation method for standalone testing without full Vehicle world object instantiation.
        /// </summary>
        public static bool IsTargetDetectedPure(
            Vector3 radarPos,
            Vector3 targetPos,
            float altitudeAgl,
            uint locomotion,
            Func<float, float, float> terrainLookup = null)
        {
            if (locomotion != VehicleLocomotion.Air)
                return false;

            var dx = targetPos.X - radarPos.X;
            var dy = targetPos.Y - radarPos.Y;
            var dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist > MaxDetectionRangeM)
                return false;

            if (altitudeAgl < MinFloorAglM || altitudeAgl > MaxCeilingAglM)
                return false;

            if (!VehicleTerrain.RadarLosClear(
                radarPos.X, radarPos.Y, radarPos.Z,
                targetPos.X, targetPos.Y, targetPos.Z,
                mastHeight: RadarStation.MastHeightM,
                targetBeaconHeight: RadarStation.TargetBeaconHeightM,
                terrainLookup: terrainLookup))
            {
                return false;
            }

            return true;
        }

        public static void Tick(double elapsedSeconds)
        {
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0) return;

            _stateBroadcastTimer += elapsedSeconds;
            bool broadcastState = _stateBroadcastTimer >= 1.0;
            if (broadcastState) _stateBroadcastTimer = 0.0;

            foreach (var station in stations.Values)
            {
                if (station.IsDestroyed)
                {
                    UnregisterStation(station.Guid.Full);
                    continue;
                }

                if (broadcastState)
                    station.BroadcastState();

                if (!station.IsActive)
                {
                    if (station.Sensor != null && (station.Sensor.IsActive || station.Sensor.ActiveTrackCount > 0))
                    {
                        station.Sensor.IsActive = false;
                        station.Sensor.ClearTracks();
                        station.BroadcastContacts(Array.Empty<AirTrack>());
                    }
                    continue;
                }

                if (station.Sensor != null && !station.Sensor.IsActive)
                    station.Sensor.IsActive = true;

                station.SweepTimer += elapsedSeconds;
                if (station.SweepTimer >= SweepIntervalSeconds)
                {
                    station.SweepTimer -= SweepIntervalSeconds;
                    if (station.SweepTimer > SweepIntervalSeconds)
                        station.SweepTimer = 0.0;

                    PerformSweep(station);
                }
            }
        }

        public static IReadOnlyList<AirTrack> PerformSweep(
            RadarStation station,
            IEnumerable<Vehicle> candidates = null,
            Func<float, float, float> terrainLookup = null,
            DateTime? nowUtc = null)
        {
            if (station == null)
                return Array.Empty<AirTrack>();

            station.UpdateSensorPosition();
            var pool = candidates ?? VehicleManager.All;
            var detectedCandidates = new List<AirTrackCandidate>();
            var radarPos = station.Position;

            foreach (var v in pool)
            {
                if (!IsTargetDetected(radarPos, v, out var rangeM, out var aglM, out var bearingRad, terrainLookup))
                    continue;

                var standing = RadarIff.ResolveStanding(v, station);
                var pilotGuid = v.Pilot;
                var pilotPlayer = pilotGuid != 0 ? PlayerManager.GetOnlinePlayer(pilotGuid) : null;
                var effPilotMonarch = pilotPlayer != null ? Command.Handlers.TownCommands.ResolveEffectiveMonarchId(pilotPlayer) : 0u;
                if (effPilotMonarch == 0 && v.OwnerMonarchId != 0)
                    effPilotMonarch = v.OwnerMonarchId;
                uint? pilotMonarchId = effPilotMonarch != 0 ? effPilotMonarch : null;

                var targetPos = new Vector3((float)v.State.X, (float)v.State.Y, (float)v.State.Z);
                var targetVel = v.WorldVelocity();

                detectedCandidates.Add(new AirTrackCandidate
                {
                    VehicleGuid = v.Guid.Full,
                    PilotGuid = pilotGuid,
                    PilotMonarchId = pilotMonarchId,
                    Standing = standing,
                    WorldPos = targetPos,
                    WorldVel = targetVel,
                    RangeM = rangeM,
                    BearingRad = bearingRad,
                    AltitudeAglM = aglM,
                });
            }

            var scanTime = nowUtc ?? DateTime.UtcNow;
            station.LastScanUtc = scanTime;
            station.Sensor.ProcessSweep(detectedCandidates, scanTime);

            var activeTracks = station.Sensor.GetActiveTracks();
            station.BroadcastContacts(activeTracks);
            return activeTracks;
        }
    }
}
