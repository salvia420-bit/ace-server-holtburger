using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace ACE.Server.Vehicles.AirDefense
{
    /// <summary>
    /// Feature 35: Live radar contact track record.
    /// </summary>
    public struct AirTrack
    {
        public uint RadarGuid;
        public uint VehicleGuid;
        public uint PilotGuid;
        public uint? PilotMonarchId;
        public IffStanding Standing;
        public Vector3 WorldPos;
        public Vector3 WorldVel;
        public float RangeM;
        public float BearingRad;
        public float AltitudeAglM;
        public int ConsecutiveHits;
        public DateTime LastSeenUtc;

        public RadarContactWire ToWire(Vector3 radarPosition)
        {
            float dx = WorldPos.X - radarPosition.X;
            float dy = WorldPos.Y - radarPosition.Y;
            ushort altAgl = (ushort)Math.Clamp(Math.Round(AltitudeAglM), 0, 65535);

            float speed = WorldVel.Length();
            byte speedU8 = (byte)Math.Clamp(Math.Round(speed), 0, 255);

            float heading = (float)Math.Atan2(WorldVel.X, WorldVel.Y);
            if (heading < 0) heading += (float)(2.0 * Math.PI);
            byte headingU8 = (byte)Math.Clamp(Math.Round((heading / (2.0 * Math.PI)) * 255.0), 0, 255);

            return new RadarContactWire
            {
                VehicleGuid = VehicleGuid,
                DxM = dx,
                DyM = dy,
                AltAglM = altAgl,
                HeadingU8 = headingU8,
                Standing = (byte)Standing,
                SpeedMpsU8 = speedU8,
                Flags = 0
            };
        }
    }

    /// <summary>
    /// Transient contact detection candidate from a 1 Hz radar scan.
    /// </summary>
    public struct AirTrackCandidate
    {
        public uint VehicleGuid;
        public uint PilotGuid;
        public uint? PilotMonarchId;
        public IffStanding Standing;
        public Vector3 WorldPos;
        public Vector3 WorldVel;
        public float RangeM;
        public float BearingRad;
        public float AltitudeAglM;
    }

    /// <summary>
    /// Turret Sensor Bus interface for querying active tracks and receiving track events.
    /// </summary>
    public interface IAirDefenseSensor
    {
        uint SensorGuid { get; }
        bool IsActive { get; set; }
        Vector3 SensorPosition { get; set; }
        float MaxRangeM { get; }
        float MaxCeilingM { get; }
        int ActiveTrackCount { get; }

        IReadOnlyList<AirTrack> GetActiveTracks();
        IReadOnlyList<AirTrack> GetHostileTracks();
        IReadOnlyList<AirTrack> GetTracksByStanding(IffStanding standing);
        bool TryGetTrack(uint vehicleGuid, out AirTrack track);
        AirTrack? GetNearestHostile(Vector3 fromPosition);

        void ProcessSweep(IReadOnlyList<AirTrackCandidate> candidates, DateTime nowUtc);
        void ClearTracks();
        VehicleRadarContactsMsg CreateRadarContactsMsg(uint parentVehicleGuid);

        event Action<IAirDefenseSensor, AirTrack> TrackAcquired;
        event Action<IAirDefenseSensor, AirTrack> TrackUpdated;
        event Action<IAirDefenseSensor, uint> TrackLost;
    }

    /// <summary>
    /// Autonomous air defense sensor implementation managing live AirTracks and wire telemetry.
    /// </summary>
    public class AirDefenseSensor : IAirDefenseSensor
    {
        private readonly Dictionary<uint, AirTrack> tracks = new Dictionary<uint, AirTrack>();
        private readonly object lockObj = new object();

        public uint SensorGuid { get; set; }
        public bool IsActive { get; set; } = true;
        public Vector3 SensorPosition { get; set; }
        public float MaxRangeM { get; set; } = 32187.0f;
        public float MaxCeilingM { get; set; } = 1550.0f;
        public TimeSpan TrackTimeout { get; set; } = TimeSpan.FromSeconds(3.0);

        public int ActiveTrackCount
        {
            get { lock (lockObj) return tracks.Count; }
        }

        public event Action<IAirDefenseSensor, AirTrack> TrackAcquired;
        public event Action<IAirDefenseSensor, AirTrack> TrackUpdated;
        public event Action<IAirDefenseSensor, uint> TrackLost;

        public AirDefenseSensor(uint sensorGuid, Vector3 sensorPosition, float maxRange = 32187.0f, float maxCeiling = 1550.0f)
        {
            SensorGuid = sensorGuid;
            SensorPosition = sensorPosition;
            MaxRangeM = maxRange;
            MaxCeilingM = maxCeiling;
        }

        public void ProcessSweep(IReadOnlyList<AirTrackCandidate> candidates, DateTime nowUtc)
        {
            var detectedGuids = new HashSet<uint>();
            var acquired = new List<AirTrack>();
            var updated = new List<AirTrack>();
            var lost = new List<uint>();

            lock (lockObj)
            {
                if (candidates != null)
                {
                    foreach (var c in candidates)
                    {
                        detectedGuids.Add(c.VehicleGuid);
                        if (tracks.TryGetValue(c.VehicleGuid, out var existing))
                        {
                            var track = new AirTrack
                            {
                                RadarGuid = SensorGuid,
                                VehicleGuid = c.VehicleGuid,
                                PilotGuid = c.PilotGuid,
                                PilotMonarchId = c.PilotMonarchId,
                                Standing = c.Standing,
                                WorldPos = c.WorldPos,
                                WorldVel = c.WorldVel,
                                RangeM = c.RangeM,
                                BearingRad = c.BearingRad,
                                AltitudeAglM = c.AltitudeAglM,
                                ConsecutiveHits = existing.ConsecutiveHits + 1,
                                LastSeenUtc = nowUtc,
                            };
                            tracks[c.VehicleGuid] = track;
                            updated.Add(track);
                        }
                        else
                        {
                            var track = new AirTrack
                            {
                                RadarGuid = SensorGuid,
                                VehicleGuid = c.VehicleGuid,
                                PilotGuid = c.PilotGuid,
                                PilotMonarchId = c.PilotMonarchId,
                                Standing = c.Standing,
                                WorldPos = c.WorldPos,
                                WorldVel = c.WorldVel,
                                RangeM = c.RangeM,
                                BearingRad = c.BearingRad,
                                AltitudeAglM = c.AltitudeAglM,
                                ConsecutiveHits = 1,
                                LastSeenUtc = nowUtc,
                            };
                            tracks[c.VehicleGuid] = track;
                            acquired.Add(track);
                        }
                    }
                }

                // Check for lost tracks exceeding timeout
                var deadGuids = new List<uint>();
                foreach (var (guid, track) in tracks)
                {
                    if (!detectedGuids.Contains(guid) && (nowUtc - track.LastSeenUtc) >= TrackTimeout)
                    {
                        deadGuids.Add(guid);
                    }
                }
                foreach (var deadGuid in deadGuids)
                {
                    tracks.Remove(deadGuid);
                    lost.Add(deadGuid);
                }
            }

            // Fire events outside lock
            foreach (var t in acquired) TrackAcquired?.Invoke(this, t);
            foreach (var t in updated) TrackUpdated?.Invoke(this, t);
            foreach (var g in lost) TrackLost?.Invoke(this, g);
        }

        public IReadOnlyList<AirTrack> GetActiveTracks()
        {
            lock (lockObj) return tracks.Values.ToList();
        }

        public IReadOnlyList<AirTrack> GetHostileTracks()
        {
            lock (lockObj) return tracks.Values.Where(t => t.Standing == IffStanding.Hostile).ToList();
        }

        public IReadOnlyList<AirTrack> GetTracksByStanding(IffStanding standing)
        {
            lock (lockObj) return tracks.Values.Where(t => t.Standing == standing).ToList();
        }

        public bool TryGetTrack(uint vehicleGuid, out AirTrack track)
        {
            lock (lockObj) return tracks.TryGetValue(vehicleGuid, out track);
        }

        public AirTrack? GetNearestHostile(Vector3 fromPosition)
        {
            if (!IsActive) return null;
            lock (lockObj)
            {
                AirTrack? best = null;
                float bestDistSq = float.MaxValue;
                foreach (var t in tracks.Values)
                {
                    if (t.Standing != IffStanding.Hostile) continue;
                    float dx = t.WorldPos.X - fromPosition.X;
                    float dy = t.WorldPos.Y - fromPosition.Y;
                    float dz = t.WorldPos.Z - fromPosition.Z;
                    float distSq = dx * dx + dy * dy + dz * dz;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        best = t;
                    }
                }
                return best;
            }
        }

        public void ClearTracks()
        {
            List<uint> lost;
            lock (lockObj)
            {
                if (tracks.Count == 0) return;
                lost = tracks.Keys.ToList();
                tracks.Clear();
            }
            foreach (var g in lost) TrackLost?.Invoke(this, g);
        }

        public VehicleRadarContactsMsg CreateRadarContactsMsg(uint parentVehicleGuid)
        {
            var msg = new VehicleRadarContactsMsg
            {
                RadarGuid = SensorGuid,
                ParentVehicle = parentVehicleGuid,
                RadarX = SensorPosition.X,
                RadarY = SensorPosition.Y,
                RadarZ = SensorPosition.Z,
                RangeM = MaxRangeM,
                CeilingM = MaxCeilingM,
            };

            lock (lockObj)
            {
                foreach (var track in tracks.Values)
                {
                    msg.Contacts.Add(track.ToWire(SensorPosition));
                }
            }

            return msg;
        }
    }

    /// <summary>
    /// Centralized registry for air defense sensors.
    /// Allows future SAM turrets to query active airspace tracks.
    /// </summary>
    public static class AirDefenseRegistry
    {
        private static readonly ConcurrentDictionary<uint, IAirDefenseSensor> sensors = new ConcurrentDictionary<uint, IAirDefenseSensor>();

        public static void RegisterSensor(IAirDefenseSensor sensor)
        {
            if (sensor != null)
                sensors[sensor.SensorGuid] = sensor;
        }

        public static void UnregisterSensor(uint sensorGuid)
        {
            sensors.TryRemove(sensorGuid, out _);
        }

        public static IAirDefenseSensor GetSensor(uint sensorGuid) =>
            sensors.TryGetValue(sensorGuid, out var s) ? s : null;

        public static IEnumerable<IAirDefenseSensor> GetAllSensors() => sensors.Values;

        public static void Clear() => sensors.Clear();

        public static AirTrack? FindNearestHostile(Vector3 fromPos, float maxRange = float.MaxValue)
        {
            AirTrack? bestTrack = null;
            float bestDistSq = maxRange * maxRange;

            foreach (var sensor in sensors.Values)
            {
                if (!sensor.IsActive) continue;
                var hostile = sensor.GetNearestHostile(fromPos);
                if (hostile.HasValue)
                {
                    float dx = hostile.Value.WorldPos.X - fromPos.X;
                    float dy = hostile.Value.WorldPos.Y - fromPos.Y;
                    float dz = hostile.Value.WorldPos.Z - fromPos.Z;
                    float distSq = dx * dx + dy * dy + dz * dz;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestTrack = hostile;
                    }
                }
            }
            return bestTrack;
        }
    }
}
