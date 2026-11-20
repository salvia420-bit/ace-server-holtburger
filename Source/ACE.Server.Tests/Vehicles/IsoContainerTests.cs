using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using IsoDeployable = ACE.Server.Vehicles.Deployables.IsoContainerDeployable;

namespace ACE.Server.Tests.Vehicles
{
    #region Opaque Test Oracle & Model Specifications for ISO Containers

    public enum IsoContainerType : uint
    {
        Standard20ft = 4000020,
        Standard40ft = 4000021,
        HighCube40ft = 4000022,
    }

    public enum ContainerDoorState : byte
    {
        Closed = 0,
        Opening = 1,
        Open = 2,
        Closing = 3,
    }

    public static class IsoContainerSpecifications
    {
        public const uint Wcid20ft = 4000020;
        public const uint Wcid40ft = 4000021;
        public const uint Wcid40ftHC = 4000022;

        public const uint KindIsoContainer20 = 10;
        public const uint KindIsoContainer40 = 11;
        public const uint KindIsoContainer40HC = 12;

        public const float FloorElevationZ = 0.162f;
        public const float StandardRoofElevationZ = 2.591f;
        public const float HighCubeRoofElevationZ = 2.896f;

        public const float RampLength = 0.85f;
        public const float WalkableNormalThreshold = 0.66417415f;
        public const float DoorAnimationDurationSec = 1.2f;

        public static readonly Dictionary<char, int> LetterWeights = new Dictionary<char, int>
        {
            ['A'] = 10, ['B'] = 12, ['C'] = 13, ['D'] = 14, ['E'] = 15, ['F'] = 16, ['G'] = 17, ['H'] = 18, ['I'] = 19, ['J'] = 20,
            ['K'] = 21, ['L'] = 23, ['M'] = 24, ['N'] = 25, ['O'] = 26, ['P'] = 27, ['Q'] = 28, ['R'] = 29, ['S'] = 30, ['T'] = 31,
            ['U'] = 32, ['V'] = 34, ['W'] = 35, ['X'] = 36, ['Y'] = 37, ['Z'] = 38
        };

        public static int ComputeIso6346CheckDigit(string owner, char category, uint serial)
        {
            if (serial > 999999)
                throw new ArgumentException($"Invalid ISO 6346 serial number (must be 0-999999): {serial}");

            var cleanedOwner = owner?.Trim().ToUpperInvariant() ?? "";
            string code;
            if (cleanedOwner.Length >= 4)
                code = $"{cleanedOwner}{serial:D6}";
            else
                code = $"{cleanedOwner}{char.ToUpperInvariant(category)}{serial:D6}";
            return ComputeIso6346CheckDigit(code);
        }

        public static int ComputeIso6346CheckDigit(string prefix, uint serial)
        {
            if (serial > 999999)
                throw new ArgumentException($"Invalid ISO 6346 serial number (must be 0-999999): {serial}");

            var cleaned = prefix?.Trim().ToUpperInvariant() ?? "";
            return ComputeIso6346CheckDigit($"{cleaned}{serial:D6}");
        }

        public static int ComputeIso6346CheckDigit(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("ISO 6346 container string cannot be null or empty.");

            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];

                // Only trim/ignore standard whitespace and hyphens
                if (char.IsWhiteSpace(ch) || ch == '-')
                    continue;

                // If any invalid characters, symbols, or embedded null bytes are present, throw ArgumentException
                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    sb.Append(char.ToUpperInvariant(ch));
                }
                else
                {
                    throw new ArgumentException($"Invalid character in ISO 6346 string: '{(ch == '\0' ? "\\0" : ch.ToString())}'");
                }
            }

            var cleaned = sb.ToString();

            // Verify that the string contains exactly 4 letters followed by 6 digits (or 4 letters + 6 digits + 1 check digit)
            if (cleaned.Length != 10 && cleaned.Length != 11)
                throw new ArgumentException($"Invalid ISO 6346 input length ({cleaned.Length}): '{raw}'");

            var prefix = cleaned.Substring(0, 4);
            var serial = cleaned.Substring(4, 6);

            if (!prefix.All(ch => ch >= 'A' && ch <= 'Z'))
                throw new ArgumentException($"Invalid ISO 6346 prefix: '{prefix}'");

            if (!serial.All(ch => ch >= '0' && ch <= '9'))
                throw new ArgumentException($"Invalid ISO 6346 serial: '{serial}'");

            if (cleaned.Length == 11 && (cleaned[10] < '0' || cleaned[10] > '9'))
                throw new ArgumentException($"Invalid ISO 6346 check digit: '{cleaned[10]}'");

            int sum = 0;
            for (int i = 0; i < 10; i++)
            {
                char ch = cleaned[i];
                int val;
                if (ch >= '0' && ch <= '9')
                {
                    val = ch - '0';
                }
                else
                {
                    if (!LetterWeights.TryGetValue(ch, out val))
                        throw new ArgumentException($"Invalid letter in ISO 6346: '{ch}'");
                }

                sum += val * (1 << i); // 2^i
            }

            int remainder = sum % 11;
            return remainder % 10; // Remainder 10 wraps to 0
        }
    }

    public class PinwheelBaySlot
    {
        public int SlotIndex { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public char Orient { get; set; }
        public float Dx { get; set; }
        public float Dy { get; set; }
        public bool Occupied { get; set; }
        public uint[] OccupiedWcids { get; } = new uint[2];
        public uint OccupiedWcid
        {
            get => OccupiedWcids[0] != 0 ? OccupiedWcids[0] : OccupiedWcids[1];
            set => OccupiedWcids[0] = value;
        }
        public PalletSize OccupiedPalletSize { get; set; } = PalletSize.None;
        public byte OccupiedSubSlots { get; set; } = 0; // bit 0: SubSlot 0, bit 1: SubSlot 1
    }

    public class MockIsoContainer
    {
        public uint Wcid { get; }
        public uint Kind { get; }
        public string IsoGroup { get; }
        public string IsoType { get; }
        public string Name { get; }

        public Vector3 ExternalDimensions { get; }
        public Vector3 InternalDimensions { get; }
        public Vector2 DoorOpeningDimensions { get; }

        public float FloorZ { get; }
        public float RoofZ { get; }
        public int MaxFullSlots { get; }
        public int MaxHalfSlots { get; }

        public bool HasForkliftPockets { get; }
        public Vector3 ForkliftPocketDimensions { get; }
        public float ForkliftPocketCenterDistance { get; }

        public bool HasGooseneckTunnel { get; }
        public Vector3 GooseneckTunnelDimensions { get; }

        public bool HasHazardChevrons { get; }
        public Vector2 CornerCastingsCenterDistance { get; }

        public Vector3 Position { get; set; } = Vector3.Zero;
        public float HeadingRad { get; set; } = 0f;

        public ContainerDoorState DoorState { get; private set; } = ContainerDoorState.Closed;
        public float DoorProgress { get; private set; } = 0.0f;

        public List<PinwheelBaySlot> Slots { get; } = new List<PinwheelBaySlot>();

        public MockIsoContainer(uint wcid, Vector3? position = null, float heading = 0f)
        {
            Wcid = wcid;
            Position = position ?? Vector3.Zero;
            HeadingRad = heading;

            switch (wcid)
            {
                case IsoContainerSpecifications.Wcid20ft:
                    Kind = IsoContainerSpecifications.KindIsoContainer20;
                    IsoGroup = "22G1";
                    IsoType = "1CC";
                    Name = "20-ft Standard ISO Container (1CC / 22G1)";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 5.898f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = IsoContainerSpecifications.FloorElevationZ;
                    RoofZ = IsoContainerSpecifications.StandardRoofElevationZ;
                    MaxFullSlots = 10;
                    MaxHalfSlots = 20;
                    HasForkliftPockets = true;
                    ForkliftPocketDimensions = new Vector3(0.356f, 0f, 0.115f);
                    ForkliftPocketCenterDistance = 2.050f;
                    HasGooseneckTunnel = false;
                    HasHazardChevrons = false;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    Initialize20ftSlots();
                    break;

                case IsoContainerSpecifications.Wcid40ft:
                    Kind = IsoContainerSpecifications.KindIsoContainer40;
                    IsoGroup = "42G1";
                    IsoType = "1AA";
                    Name = "40-ft Standard ISO Container (1AA / 42G1)";
                    ExternalDimensions = new Vector3(2.438f, 12.192f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 12.032f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = IsoContainerSpecifications.FloorElevationZ;
                    RoofZ = IsoContainerSpecifications.StandardRoofElevationZ;
                    MaxFullSlots = 21;
                    MaxHalfSlots = 42;
                    HasForkliftPockets = false; // Strictly prohibited per ISO 1496-1
                    HasGooseneckTunnel = false;
                    HasHazardChevrons = false;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 11.985f);
                    Initialize40ftSlots();
                    break;

                case IsoContainerSpecifications.Wcid40ftHC:
                    Kind = IsoContainerSpecifications.KindIsoContainer40HC;
                    IsoGroup = "45G1";
                    IsoType = "1AAA";
                    Name = "40-ft High-Cube ISO Container (1AAA / 45G1)";
                    ExternalDimensions = new Vector3(2.438f, 12.192f, 2.896f);
                    InternalDimensions = new Vector3(2.352f, 12.032f, 2.698f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.585f);
                    FloorZ = IsoContainerSpecifications.FloorElevationZ;
                    RoofZ = IsoContainerSpecifications.HighCubeRoofElevationZ;
                    MaxFullSlots = 21;
                    MaxHalfSlots = 42;
                    HasForkliftPockets = false;
                    HasGooseneckTunnel = true;
                    GooseneckTunnelDimensions = new Vector3(1.020f, 3.150f, 0.120f);
                    HasHazardChevrons = true;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 11.985f);
                    Initialize40ftSlots();
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(wcid), $"Unknown container WCID: {wcid}");
            }
        }

        private void Initialize20ftSlots()
        {
            Slots.Clear();
            (float x, float y, char orient, float dx, float dy)[] rawSlots = new[]
            {
                (-0.5080f, +2.3889f, 'X', 1.2192f, 1.0160f),
                (+0.6096f, +2.2873f, 'Y', 1.0160f, 1.2192f),
                (+0.5080f, +1.1697f, 'X', 1.2192f, 1.0160f),
                (-0.6096f, +1.2713f, 'Y', 1.0160f, 1.2192f),
                (-0.5080f, +0.1016f, 'X', 1.2192f, 1.0160f),
                (+0.6096f, -0.0000f, 'Y', 1.0160f, 1.2192f),
                (+0.5080f, -1.1176f, 'X', 1.2192f, 1.0160f),
                (-0.6096f, -1.0160f, 'Y', 1.0160f, 1.2192f),
                (-0.5080f, -2.2873f, 'Y', 1.0160f, 1.2192f),
                (+0.5080f, -2.2873f, 'Y', 1.0160f, 1.2192f),
            };

            for (int i = 0; i < rawSlots.Length; i++)
            {
                var r = rawSlots[i];
                Slots.Add(new PinwheelBaySlot { SlotIndex = i, X = r.x, Y = r.y, Orient = r.orient, Dx = r.dx, Dy = r.dy });
            }
        }

        private void Initialize40ftSlots()
        {
            Slots.Clear();
            float[] quadCenters = new[] { +4.8768f, +2.6416f, +0.4064f, -1.8288f };
            int idx = 0;
            for (int q = 0; q < quadCenters.Length; q++)
            {
                float yc = quadCenters[q];
                Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = -0.5080f, Y = yc + 0.6096f, Orient = 'X', Dx = 1.2192f, Dy = 1.0160f });
                Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = +0.6096f, Y = yc + 0.5080f, Orient = 'Y', Dx = 1.0160f, Dy = 1.2192f });
                Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = +0.5080f, Y = yc - 0.6096f, Orient = 'X', Dx = 1.2192f, Dy = 1.0160f });
                Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = -0.6096f, Y = yc - 0.5080f, Orient = 'Y', Dx = 1.0160f, Dy = 1.2192f });
            }

            // Asymmetric rear tier (5 slots)
            Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = -0.5368f, Y = -3.4544f, Orient = 'X', Dx = 1.2192f, Dy = 1.0160f });
            Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = -0.5368f, Y = -4.4704f, Orient = 'X', Dx = 1.2192f, Dy = 1.0160f });
            Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = -0.5368f, Y = -5.4864f, Orient = 'X', Dx = 1.2192f, Dy = 1.0160f });
            Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = +0.6384f, Y = -3.5560f, Orient = 'Y', Dx = 1.0160f, Dy = 1.2192f });
            Slots.Add(new PinwheelBaySlot { SlotIndex = idx++, X = +0.6384f, Y = -4.7752f, Orient = 'Y', Dx = 1.0160f, Dy = 1.2192f });
        }

        public void SetDoorProgress(float progress)
        {
            if (float.IsNaN(progress))
            {
                DoorProgress = 0.0f;
                DoorState = ContainerDoorState.Closed;
                return;
            }

            DoorProgress = Math.Clamp(progress, 0.0f, 1.0f);
            if (DoorProgress <= 0.0f)
                DoorState = ContainerDoorState.Closed;
            else if (DoorProgress >= 1.0f)
                DoorState = ContainerDoorState.Open;
            else if (DoorState == ContainerDoorState.Closed)
                DoorState = ContainerDoorState.Opening;
            else if (DoorState == ContainerDoorState.Open)
                DoorState = ContainerDoorState.Closing;
        }

        public void ToggleDoors()
        {
            switch (DoorState)
            {
                case ContainerDoorState.Closed:
                    DoorState = ContainerDoorState.Opening;
                    break;
                case ContainerDoorState.Open:
                    DoorState = ContainerDoorState.Closing;
                    break;
                case ContainerDoorState.Opening:
                    DoorState = ContainerDoorState.Closing;
                    break;
                case ContainerDoorState.Closing:
                    DoorState = ContainerDoorState.Opening;
                    break;
            }
        }

        public void Tick(double elapsedSeconds)
        {
            if (DoorState == ContainerDoorState.Closed || DoorState == ContainerDoorState.Open)
                return;

            if (double.IsNaN(elapsedSeconds) || elapsedSeconds <= 0.0)
                return;

            float delta = (float)(elapsedSeconds / (double)IsoContainerSpecifications.DoorAnimationDurationSec);

            if (DoorState == ContainerDoorState.Opening)
            {
                DoorProgress = Math.Clamp(DoorProgress + delta, 0.0f, 1.0f);
                if (DoorProgress >= 0.9999f)
                {
                    DoorProgress = 1.0f;
                    DoorState = ContainerDoorState.Open;
                }
            }
            else if (DoorState == ContainerDoorState.Closing)
            {
                DoorProgress = Math.Clamp(DoorProgress - delta, 0.0f, 1.0f);
                if (DoorProgress <= 0.0001f)
                {
                    DoorProgress = 0.0f;
                    DoorState = ContainerDoorState.Closed;
                }
            }
        }

        public bool TryLoadWcid(int slotIndex, uint wcid, PalletSize palletSize, byte subSlot = 0, bool ignoreDoorState = false)
        {
            // Doors must be sufficiently open to load
            if (!ignoreDoorState && DoorProgress < 0.8f)
                return false;

            if (slotIndex < 0 || slotIndex >= Slots.Count)
                return false;

            var slot = Slots[slotIndex];

            if (palletSize == PalletSize.Full)
            {
                // Full pallet requires entire slot free
                if (slot.Occupied || slot.OccupiedSubSlots != 0)
                    return false;

                slot.Occupied = true;
                slot.OccupiedWcids[0] = wcid;
                slot.OccupiedWcids[1] = 0;
                slot.OccupiedPalletSize = PalletSize.Full;
                slot.OccupiedSubSlots = 0x03; // both subslots
                return true;
            }
            else if (palletSize == PalletSize.Half)
            {
                // Half pallet occupies subslot 0 or 1
                int sub = subSlot & 1;
                byte mask = (byte)(1 << sub);
                if ((slot.OccupiedSubSlots & mask) != 0 || (slot.OccupiedPalletSize == PalletSize.Full))
                    return false;

                slot.OccupiedSubSlots |= mask;
                slot.OccupiedWcids[sub] = wcid;
                slot.OccupiedPalletSize = PalletSize.Half;
                if (slot.OccupiedSubSlots == 0x03)
                    slot.Occupied = true;
                return true;
            }

            return false;
        }

        public bool TryUnpackSlot(int slotIndex, out uint wcid, sbyte subSlot = -1)
        {
            wcid = 0;
            if (DoorProgress < 0.8f)
                return false;

            if (slotIndex < 0 || slotIndex >= Slots.Count)
                return false;

            var slot = Slots[slotIndex];
            if (!slot.Occupied && slot.OccupiedSubSlots == 0)
                return false;

            if (slot.OccupiedPalletSize == PalletSize.Full)
            {
                wcid = slot.OccupiedWcids[0];
                slot.Occupied = false;
                slot.OccupiedWcids[0] = 0;
                slot.OccupiedWcids[1] = 0;
                slot.OccupiedPalletSize = PalletSize.None;
                slot.OccupiedSubSlots = 0;
                return true;
            }
            else if (slot.OccupiedPalletSize == PalletSize.Half)
            {
                int targetSub;
                if (subSlot == 0 || subSlot == 1)
                {
                    targetSub = subSlot;
                    if ((slot.OccupiedSubSlots & (1 << targetSub)) == 0)
                        return false;
                }
                else
                {
                    targetSub = (slot.OccupiedSubSlots & 0x01) != 0 ? 0 : 1;
                    if ((slot.OccupiedSubSlots & (1 << targetSub)) == 0)
                        return false;
                }

                wcid = slot.OccupiedWcids[targetSub];
                slot.OccupiedWcids[targetSub] = 0;
                slot.OccupiedSubSlots &= (byte)~(1 << targetSub);
                slot.Occupied = false;
                if (slot.OccupiedSubSlots == 0)
                {
                    slot.OccupiedPalletSize = PalletSize.None;
                }
                return true;
            }

            return false;
        }

        public int UnpackAll(out List<uint> unpackedWcids)
        {
            unpackedWcids = new List<uint>();
            if (DoorProgress < 0.8f)
                return 0;

            foreach (var slot in Slots)
            {
                if (slot.Occupied || slot.OccupiedSubSlots != 0)
                {
                    if (slot.OccupiedPalletSize == PalletSize.Full)
                    {
                        if (slot.OccupiedWcids[0] != 0)
                            unpackedWcids.Add(slot.OccupiedWcids[0]);

                        slot.Occupied = false;
                        slot.OccupiedWcids[0] = 0;
                        slot.OccupiedWcids[1] = 0;
                        slot.OccupiedPalletSize = PalletSize.None;
                        slot.OccupiedSubSlots = 0;
                    }
                    else if (slot.OccupiedPalletSize == PalletSize.Half)
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            if ((slot.OccupiedSubSlots & (1 << i)) != 0 && slot.OccupiedWcids[i] != 0)
                            {
                                unpackedWcids.Add(slot.OccupiedWcids[i]);
                                slot.OccupiedWcids[i] = 0;
                            }
                        }

                        slot.Occupied = false;
                        slot.OccupiedPalletSize = PalletSize.None;
                        slot.OccupiedSubSlots = 0;
                    }
                }
            }

            return unpackedWcids.Count;
        }

        public BridgeSupport ProbeWalkableSupport(float worldX, float worldY, float worldZ)
        {
            // Transform world coordinate into container local frame
            float dx = worldX - Position.X;
            float dy = worldY - Position.Y;
            float cosH = (float)Math.Cos(-HeadingRad);
            float sinH = (float)Math.Sin(-HeadingRad);

            float localX = dx * cosH - dy * sinH;
            float localY = dx * sinH + dy * cosH;

            float halfExtW = ExternalDimensions.X / 2f;
            float halfExtL = ExternalDimensions.Y / 2f;
            float halfIntW = InternalDimensions.X / 2f;
            float halfIntL = InternalDimensions.Y / 2f;

            // 1. Roof Support
            if (Math.Abs(localX) <= halfExtW && Math.Abs(localY) <= halfExtL)
            {
                float deckZ = Position.Z + RoofZ;
                if (Math.Abs(worldZ - deckZ) <= 0.5f)
                {
                    return new BridgeSupport
                    {
                        Found = true,
                        DeckZ = deckZ,
                        Nx = 0,
                        Ny = 0,
                        Nz = 1.0,
                    };
                }
            }

            // 2. Interior Floor Support
            if (DoorProgress > 0.05f) // Doors open
            {
                if (Math.Abs(localX) <= halfIntW && Math.Abs(localY) <= halfIntL)
                {
                    float deckZ = Position.Z + FloorZ;
                    if (Math.Abs(worldZ - deckZ) <= 0.5f)
                    {
                        return new BridgeSupport
                        {
                            Found = true,
                            DeckZ = deckZ,
                            Nx = 0,
                            Ny = 0,
                            Nz = 1.0,
                        };
                    }
                }
            }

            // 3. Fold-Down Ramp Support
            if (DoorProgress > 0.05f)
            {
                float rampStartY = -halfExtL;
                float rampEndY = rampStartY - IsoContainerSpecifications.RampLength;
                float halfDoorW = DoorOpeningDimensions.X / 2f;

                if (Math.Abs(localX) <= halfDoorW && localY <= rampStartY && localY >= rampEndY)
                {
                    float t = (rampStartY - localY) / IsoContainerSpecifications.RampLength; // 0.0 at container threshold, 1.0 at ground tip
                    float localDeckZ = FloorZ * (1.0f - t);
                    float deckZ = Position.Z + localDeckZ;

                    if (Math.Abs(worldZ - deckZ) <= 0.5f)
                    {
                        // Ramp slopes down along local -Y: local normal = (0, -sin(theta), cos(theta))
                        float sinTheta = FloorZ / IsoContainerSpecifications.RampLength;
                        float theta = (float)Math.Asin(sinTheta);
                        float cosTheta = (float)Math.Cos(theta);

                        // Rotate local normal by container HeadingRad
                        float nx = sinTheta * (float)Math.Sin(HeadingRad);
                        float ny = -sinTheta * (float)Math.Cos(HeadingRad);
                        float nz = cosTheta;

                        return new BridgeSupport
                        {
                            Found = true,
                            DeckZ = deckZ,
                            Nx = nx,
                            Ny = ny,
                            Nz = nz,
                        };
                    }
                }
            }

            return default;
        }
    }

    #endregion

    /// <summary>
    /// Comprehensive 5-Tier End-to-End Server Test Suite for ISO Shipping Containers
    /// (20ft 22G1, 40ft 42G1, 40HC 45G1) & North American GMA Pallet Ecosystem.
    /// Conforms to ISO 668, ISO 1496-1, ISO 1161, ISO 6346, ANSI MH1 / ISO 6780, and PROJECT.md.
    /// </summary>
    [TestClass]
    public class IsoContainerTests
    {
        [ClassInitialize]
        public static void SetUp(TestContext context)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        #region Tier 1: Construction, Dimensions, Capacities & Weenie Setup (9 Tests)

        [TestMethod]
        public void T1_1_C20_ConstructionAndDimensions()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);

            Assert.AreEqual(IsoContainerSpecifications.Wcid20ft, c20.Wcid);
            Assert.AreEqual(IsoContainerSpecifications.KindIsoContainer20, c20.Kind);
            Assert.AreEqual("22G1", c20.IsoGroup);
            Assert.AreEqual("1CC", c20.IsoType);

            Assert.AreEqual(2.438f, c20.ExternalDimensions.X, 1e-3f, "20ft external width 2.438m");
            Assert.AreEqual(6.058f, c20.ExternalDimensions.Y, 1e-3f, "20ft external length 6.058m");
            Assert.AreEqual(2.591f, c20.ExternalDimensions.Z, 1e-3f, "20ft external height 2.591m (8ft 6in)");

            Assert.AreEqual(2.352f, c20.InternalDimensions.X, 1e-3f, "20ft internal width 2.352m");
            Assert.AreEqual(5.898f, c20.InternalDimensions.Y, 1e-3f, "20ft internal length 5.898m");
            Assert.AreEqual(2.393f, c20.InternalDimensions.Z, 1e-3f, "20ft internal height 2.393m");

            Assert.AreEqual(2.340f, c20.DoorOpeningDimensions.X, 1e-3f, "20ft door width 2.340m");
            Assert.AreEqual(2.280f, c20.DoorOpeningDimensions.Y, 1e-3f, "20ft door height 2.280m");

            Assert.AreEqual(0.162f, c20.FloorZ, 1e-3f, "28mm marine wood floor elevation 0.162m");
            Assert.AreEqual(2.591f, c20.RoofZ, 1e-3f, "roof elevation 2.591m");
        }

        [TestMethod]
        public void T1_1_C40_ConstructionAndDimensions()
        {
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);

            Assert.AreEqual(IsoContainerSpecifications.Wcid40ft, c40.Wcid);
            Assert.AreEqual(IsoContainerSpecifications.KindIsoContainer40, c40.Kind);
            Assert.AreEqual("42G1", c40.IsoGroup);
            Assert.AreEqual("1AA", c40.IsoType);

            Assert.AreEqual(2.438f, c40.ExternalDimensions.X, 1e-3f, "40ft external width 2.438m");
            Assert.AreEqual(12.192f, c40.ExternalDimensions.Y, 1e-3f, "40ft external length 12.192m (40ft 0in)");
            Assert.AreEqual(2.591f, c40.ExternalDimensions.Z, 1e-3f, "40ft external height 2.591m (8ft 6in)");

            Assert.AreEqual(2.352f, c40.InternalDimensions.X, 1e-3f, "40ft internal width 2.352m");
            Assert.AreEqual(12.032f, c40.InternalDimensions.Y, 1e-3f, "40ft internal length 12.032m");
            Assert.AreEqual(2.393f, c40.InternalDimensions.Z, 1e-3f, "40ft internal height 2.393m");

            Assert.AreEqual(2.340f, c40.DoorOpeningDimensions.X, 1e-3f, "40ft door width 2.340m");
            Assert.AreEqual(2.280f, c40.DoorOpeningDimensions.Y, 1e-3f, "40ft door height 2.280m");

            Assert.AreEqual(0.162f, c40.FloorZ, 1e-3f);
            Assert.AreEqual(2.591f, c40.RoofZ, 1e-3f);
        }

        [TestMethod]
        public void T1_1_C40HC_ConstructionAndDimensions()
        {
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);

            Assert.AreEqual(IsoContainerSpecifications.Wcid40ftHC, c40hc.Wcid);
            Assert.AreEqual(IsoContainerSpecifications.KindIsoContainer40HC, c40hc.Kind);
            Assert.AreEqual("45G1", c40hc.IsoGroup);
            Assert.AreEqual("1AAA", c40hc.IsoType);

            Assert.AreEqual(2.438f, c40hc.ExternalDimensions.X, 1e-3f, "40HC external width 2.438m");
            Assert.AreEqual(12.192f, c40hc.ExternalDimensions.Y, 1e-3f, "40HC external length 12.192m");
            Assert.AreEqual(2.896f, c40hc.ExternalDimensions.Z, 1e-3f, "40HC external height 2.896m (9ft 6in)");

            Assert.AreEqual(2.352f, c40hc.InternalDimensions.X, 1e-3f, "40HC internal width 2.352m");
            Assert.AreEqual(12.032f, c40hc.InternalDimensions.Y, 1e-3f, "40HC internal length 12.032m");
            Assert.AreEqual(2.698f, c40hc.InternalDimensions.Z, 1e-3f, "40HC internal height 2.698m");

            Assert.AreEqual(2.340f, c40hc.DoorOpeningDimensions.X, 1e-3f, "40HC door width 2.340m");
            Assert.AreEqual(2.585f, c40hc.DoorOpeningDimensions.Y, 1e-3f, "40HC door height 2.585m");

            Assert.AreEqual(0.162f, c40hc.FloorZ, 1e-3f);
            Assert.AreEqual(2.896f, c40hc.RoofZ, 1e-3f);
        }

        [TestMethod]
        public void T1_1_ForkliftPocketsStrictlyOn20ft()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);

            Assert.IsTrue(c20.HasForkliftPockets, "20ft container must have forklift pockets");
            Assert.AreEqual(2.050f, c20.ForkliftPocketCenterDistance, 1e-3f, "c-c distance 2.050m");
            Assert.AreEqual(0.356f, c20.ForkliftPocketDimensions.X, 1e-3f, "pocket width 0.356m (14 in)");
            Assert.AreEqual(0.115f, c20.ForkliftPocketDimensions.Z, 1e-3f, "pocket height 0.115m (4.5 in)");

            Assert.IsFalse(c40.HasForkliftPockets, "40ft container forklift pockets strictly prohibited per ISO 1496-1");
            Assert.IsFalse(c40hc.HasForkliftPockets, "40HC container forklift pockets strictly prohibited per ISO 1496-1");
        }

        [TestMethod]
        public void T1_1_GooseneckTunnelStrictlyOn40HC()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);

            Assert.IsFalse(c20.HasGooseneckTunnel, "20ft has no gooseneck tunnel");
            Assert.IsFalse(c40.HasGooseneckTunnel, "40ft standard has no gooseneck tunnel");

            Assert.IsTrue(c40hc.HasGooseneckTunnel, "40HC must have ISO 668 Annex C Gooseneck tunnel");
            Assert.AreEqual(1.020f, c40hc.GooseneckTunnelDimensions.X, 1e-3f, "tunnel width 1.020m");
            Assert.AreEqual(3.150f, c40hc.GooseneckTunnelDimensions.Y, 1e-3f, "tunnel length 3.150m");
            Assert.AreEqual(0.120f, c40hc.GooseneckTunnelDimensions.Z, 1e-3f, "tunnel recess depth 0.120m");
        }

        [TestMethod]
        public void T1_1_HazardChevronsStrictlyOn40HC()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);

            Assert.IsFalse(c20.HasHazardChevrons, "20ft container has no hazard chevrons");
            Assert.IsFalse(c40.HasHazardChevrons, "40ft standard has no hazard chevrons");
            Assert.IsTrue(c40hc.HasHazardChevrons, "40HC container must have yellow/black 9'6\" hazard chevrons per ISO 6346");
        }

        [TestMethod]
        public void T1_1_CornerCastingsSpacing()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);

            // Transverse center-to-center spacing is constant across all ISO containers: 2.259m
            Assert.AreEqual(2.259f, c20.CornerCastingsCenterDistance.X, 1e-3f);
            Assert.AreEqual(2.259f, c40.CornerCastingsCenterDistance.X, 1e-3f);
            Assert.AreEqual(2.259f, c40hc.CornerCastingsCenterDistance.X, 1e-3f);

            // Longitudinal center-to-center spacing:
            Assert.AreEqual(5.853f, c20.CornerCastingsCenterDistance.Y, 1e-3f, "20ft longitudinal c-c 5.853m");
            Assert.AreEqual(11.985f, c40.CornerCastingsCenterDistance.Y, 1e-3f, "40ft longitudinal c-c 11.985m");
            Assert.AreEqual(11.985f, c40hc.CornerCastingsCenterDistance.Y, 1e-3f, "40HC longitudinal c-c 11.985m");
        }

        [TestMethod]
        public void T1_1_PalletCapacityRatings()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);

            Assert.AreEqual(10, c20.MaxFullSlots, "20ft holds 10 Full GMA pallets");
            Assert.AreEqual(20, c20.MaxHalfSlots, "20ft holds 20 Half GMA pallets");
            Assert.AreEqual(10, c20.Slots.Count, "20ft floor grid has 10 defined slot locations");

            Assert.AreEqual(21, c40.MaxFullSlots, "40ft holds 21 Full GMA pallets");
            Assert.AreEqual(42, c40.MaxHalfSlots, "40ft holds 42 Half GMA pallets");
            Assert.AreEqual(21, c40.Slots.Count, "40ft floor grid has 21 defined slot locations");

            Assert.AreEqual(21, c40hc.MaxFullSlots, "40HC holds 21 Full GMA pallets");
            Assert.AreEqual(42, c40hc.MaxHalfSlots, "40HC holds 42 Half GMA pallets");
            Assert.AreEqual(21, c40hc.Slots.Count, "40HC floor grid has 21 defined slot locations");
        }

        [TestMethod]
        public void T1_1_WeenieSetupInvariants()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            Assert.IsTrue(c20.Name.Contains("20-ft Standard ISO Container"));

            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            Assert.IsTrue(c40.Name.Contains("40-ft Standard ISO Container"));

            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC);
            Assert.IsTrue(c40hc.Name.Contains("40-ft High-Cube ISO Container"));
        }

        #endregion

        #region Tier 2: Door State Machine & 1.2-Second Timing (7 Tests)

        [TestMethod]
        public void T2_1_DoorInitialStateClosed()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            Assert.AreEqual(ContainerDoorState.Closed, c.DoorState);
            Assert.AreEqual(0.0f, c.DoorProgress, 1e-4f);
        }

        [TestMethod]
        public void T2_1_DoorOpenSequence1_2Seconds()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c.ToggleDoors();
            Assert.AreEqual(ContainerDoorState.Opening, c.DoorState);

            // Tick 0.6s (halfway)
            c.Tick(0.6);
            Assert.AreEqual(ContainerDoorState.Opening, c.DoorState);
            Assert.AreEqual(0.5f, c.DoorProgress, 1e-3f, "Halfway progress must equal 0.50");

            // Tick another 0.6s (full completion)
            c.Tick(0.6);
            Assert.AreEqual(ContainerDoorState.Open, c.DoorState);
            Assert.AreEqual(1.0f, c.DoorProgress, 1e-4f, "Completed progress must equal 1.00");
        }

        [TestMethod]
        public void T2_1_DoorCloseSequence1_2Seconds()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c.SetDoorProgress(1.0f);
            Assert.AreEqual(ContainerDoorState.Open, c.DoorState);

            c.ToggleDoors();
            Assert.AreEqual(ContainerDoorState.Closing, c.DoorState);

            // Tick 0.6s (halfway)
            c.Tick(0.6);
            Assert.AreEqual(ContainerDoorState.Closing, c.DoorState);
            Assert.AreEqual(0.5f, c.DoorProgress, 1e-3f);

            // Tick another 0.6s (full closure)
            c.Tick(0.6);
            Assert.AreEqual(ContainerDoorState.Closed, c.DoorState);
            Assert.AreEqual(0.0f, c.DoorProgress, 1e-4f);
        }

        [TestMethod]
        public void T2_1_DoorMidTransitionReversalOpeningToClosing()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c.ToggleDoors(); // Starts opening
            c.Tick(0.54);   // Progress = 0.54 / 1.2 = 0.45f
            Assert.AreEqual(0.45f, c.DoorProgress, 1e-3f);
            Assert.AreEqual(ContainerDoorState.Opening, c.DoorState);

            // Player toggles door mid-transition
            c.ToggleDoors();
            Assert.AreEqual(ContainerDoorState.Closing, c.DoorState, "State switches smoothly to Closing");
            Assert.AreEqual(0.45f, c.DoorProgress, 1e-3f, "Progress does not snap on reversal");

            // Ticking continues backwards from 0.45f
            c.Tick(0.24); // 0.24 / 1.2 = 0.20f reduction -> 0.25f
            Assert.AreEqual(0.25f, c.DoorProgress, 1e-3f);
        }

        [TestMethod]
        public void T2_1_DoorMidTransitionReversalClosingToOpening()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c.SetDoorProgress(1.0f);
            c.ToggleDoors(); // Starts closing
            c.Tick(0.48);   // Progress = 1.0 - (0.48 / 1.2) = 0.60f
            Assert.AreEqual(0.60f, c.DoorProgress, 1e-3f);
            Assert.AreEqual(ContainerDoorState.Closing, c.DoorState);

            // Player toggles door mid-transition
            c.ToggleDoors();
            Assert.AreEqual(ContainerDoorState.Opening, c.DoorState, "State switches smoothly to Opening");
            Assert.AreEqual(0.60f, c.DoorProgress, 1e-3f, "Progress does not snap on reversal");

            // Ticking advances forward from 0.60f
            c.Tick(0.24); // 0.60 + 0.20 = 0.80f
            Assert.AreEqual(0.80f, c.DoorProgress, 1e-3f);
        }

        [TestMethod]
        public void T2_1_DoorProgressClampingUnderAndOvershoot()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);

            // 1. Negative delta & jitter while Opening
            c.ToggleDoors(); // State becomes Opening, DoorProgress = 0.0f
            Assert.AreEqual(ContainerDoorState.Opening, c.DoorState);

            c.Tick(-5.0); // Negative delta during Opening must not breach lower bound
            Assert.IsTrue(c.DoorProgress >= 0.0f && c.DoorProgress <= 1.0f, $"DoorProgress breached bounds on negative delta: {c.DoorProgress}");
            Assert.AreEqual(0.0f, c.DoorProgress, 1e-4f);
            Assert.AreEqual(ContainerDoorState.Opening, c.DoorState);

            c.Tick(double.NaN); // NaN delta must be guarded
            Assert.IsTrue(c.DoorProgress >= 0.0f && c.DoorProgress <= 1.0f);
            Assert.AreEqual(0.0f, c.DoorProgress, 1e-4f);

            c.Tick(0.6); // Progress halfway = 0.5f
            Assert.AreEqual(0.5f, c.DoorProgress, 1e-3f);
            c.Tick(-5.0); // Negative delta mid-transition must not move progress backwards
            Assert.IsTrue(c.DoorProgress >= 0.0f && c.DoorProgress <= 1.0f);
            Assert.AreEqual(0.5f, c.DoorProgress, 1e-3f);

            // 2. Overshoot opening
            c.Tick(10.0);
            Assert.AreEqual(1.0f, c.DoorProgress, 1e-4f);
            Assert.AreEqual(ContainerDoorState.Open, c.DoorState);

            // 3. Negative delta & jitter while Closing
            c.ToggleDoors(); // State becomes Closing, DoorProgress = 1.0f
            Assert.AreEqual(ContainerDoorState.Closing, c.DoorState);

            c.Tick(-5.0); // Negative delta during Closing must not breach upper bound
            Assert.IsTrue(c.DoorProgress >= 0.0f && c.DoorProgress <= 1.0f, $"DoorProgress breached bounds on negative delta: {c.DoorProgress}");
            Assert.AreEqual(1.0f, c.DoorProgress, 1e-4f);
            Assert.AreEqual(ContainerDoorState.Closing, c.DoorState);

            c.Tick(double.NaN); // NaN delta must be guarded
            Assert.IsTrue(c.DoorProgress >= 0.0f && c.DoorProgress <= 1.0f);
            Assert.AreEqual(1.0f, c.DoorProgress, 1e-4f);

            c.Tick(0.6); // Progress halfway down = 0.5f
            Assert.AreEqual(0.5f, c.DoorProgress, 1e-3f);
            c.Tick(-5.0); // Negative delta mid-closing must not move progress
            Assert.IsTrue(c.DoorProgress >= 0.0f && c.DoorProgress <= 1.0f);
            Assert.AreEqual(0.5f, c.DoorProgress, 1e-3f);

            // 4. Overshoot closing
            c.Tick(10.0);
            Assert.AreEqual(0.0f, c.DoorProgress, 1e-4f);
            Assert.AreEqual(ContainerDoorState.Closed, c.DoorState);
        }

        [TestMethod]
        public void T2_1_DoorSmoothMonotonicTrajectory()
        {
            var c = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c.ToggleDoors();

            int frames = 72; // 60 Hz for 1.2s
            double dt = 1.2 / frames;
            float prevProgress = 0.0f;

            for (int i = 1; i <= frames; i++)
            {
                c.Tick(dt);
                Assert.IsTrue(c.DoorProgress >= prevProgress, $"Door progress must be monotonic at frame {i}");
                Assert.IsTrue(c.DoorProgress <= 1.0f, "Door progress must not exceed 1.0f");
                prevProgress = c.DoorProgress;
            }

            Assert.AreEqual(1.0f, c.DoorProgress, 1e-4f);
            Assert.AreEqual(ContainerDoorState.Open, c.DoorState);
        }

        #endregion

        #region Tier 3: ISO 6346 Modulo-11 Check Digit Algorithm (6 Tests)

        [TestMethod]
        [DataRow('A', 10)]
        [DataRow('B', 12)]
        [DataRow('C', 13)]
        [DataRow('H', 18)]
        [DataRow('J', 20)]
        [DataRow('K', 21)]
        [DataRow('L', 23)]
        [DataRow('U', 32)]
        [DataRow('Z', 38)]
        public void T3_1_LetterWeightsSkippingMultiplesOf11(char letter, int expectedWeight)
        {
            Assert.IsTrue(IsoContainerSpecifications.LetterWeights.TryGetValue(letter, out int actualWeight));
            Assert.AreEqual(expectedWeight, actualWeight);

            // Multiples of 11 must never appear in ISO 6346 letter weights table
            Assert.AreNotEqual(11, actualWeight, "Weight 11 must be skipped");
            Assert.AreNotEqual(22, actualWeight, "Weight 22 must be skipped");
            Assert.AreNotEqual(33, actualWeight, "Weight 33 must be skipped");
        }

        [TestMethod]
        public void T3_1_PowersOfTwoPositionalWeights()
        {
            int[] expectedWeights = new[] { 1, 2, 4, 8, 16, 32, 64, 128, 256, 512 };
            for (int i = 0; i < 10; i++)
            {
                int weight = 1 << i;
                Assert.AreEqual(expectedWeights[i], weight, $"Position {i} weight must equal 2^{i}");
            }
        }

        [TestMethod]
        [DataRow("HLTU100004", 0, 0)]
        [DataRow("HLTU100006", 1, 1)]
        [DataRow("HLTU100008", 2, 2)]
        [DataRow("CSQU305438", 3, 3)]
        [DataRow("HLTU100001", 4, 4)]
        [DataRow("HLTU100003", 5, 5)]
        [DataRow("HLTU100005", 6, 6)]
        [DataRow("HLTU100007", 7, 7)]
        [DataRow("HLTU100009", 8, 8)]
        [DataRow("HLTU100000", 9, 9)]
        [DataRow("HLTU100002", 10, 0)] // Critical edge case: remainder 10 maps to 0
        public void T3_1_ExhaustiveRemainderMatrix0To10(string code, int expectedRemainder, int expectedCheckDigit)
        {
            int checkDigit = IsoContainerSpecifications.ComputeIso6346CheckDigit(code);
            Assert.AreEqual(expectedCheckDigit, checkDigit, $"Code {code} with remainder {expectedRemainder} must yield check digit {expectedCheckDigit}");
        }

        [TestMethod]
        public void T3_1_CriticalRemainder10MappingTo0()
        {
            // Explicit standalone verification of HLTU 100002 -> remainder 10 -> check digit 0
            int checkDigit = IsoContainerSpecifications.ComputeIso6346CheckDigit("HLT", 'U', 100002);
            Assert.AreEqual(0, checkDigit, "Remainder 10 must wrap to 0 per ISO 6346 specification");
        }

        [TestMethod]
        public void T3_1_FormattingAndSanitization()
        {
            Assert.AreEqual(3, IsoContainerSpecifications.ComputeIso6346CheckDigit("csqu", 'u', 305438));
            Assert.AreEqual(3, IsoContainerSpecifications.ComputeIso6346CheckDigit("csq", 'u', 305438));
            Assert.AreEqual(3, IsoContainerSpecifications.ComputeIso6346CheckDigit("csqu", 305438));
            Assert.AreEqual(3, IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU-305438"));
            Assert.AreEqual(3, IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU 305438"));
            Assert.AreEqual(0, IsoContainerSpecifications.ComputeIso6346CheckDigit("hltu-100002-0"));
        }

        [TestMethod]
        public void T3_1_RejectionOfInvalidInputs()
        {
            // Null, empty, whitespace
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit(null));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit(""));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("    "));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("\t\n\r"));

            // Too short lengths (< 10)
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("A"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("ABC"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("ABCD"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQ123"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU12345"));

            // Too long lengths (> 11)
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU12345678"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU-123456-12"));

            // Numeric or non-letter characters in owner prefix
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("1234123456"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("C2QU123456"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CS3U123456"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQ4123456"));

            // Non-digits in serial number
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU12345A"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQUABCDEF"));

            // Non-digit in 11th character check digit position
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU123456A"));

            // Hostile characters, embedded null bytes, and symbols
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU123456\0"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU12345@6"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQ@123456"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU12345$"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU-123456!"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("CSQU#123456"));

            // Non-ASCII Unicode characters
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("ÉLTU100002"));
            Assert.ThrowsExactly<ArgumentException>(() => IsoContainerSpecifications.ComputeIso6346CheckDigit("🚢LTU100002"));
        }

        #endregion

        #region Tier 4: Multi-Unit Packing, Loading & Unpacking Across All 9 Deployables (8 Tests)

        [TestMethod]
        public void T4_1_LoadAllNineDeployablesInto20ftBay()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c20.SetDoorProgress(1.0f); // Doors must be open

            // 9 Deployables from specification:
            // 4000002 AN/TPS-1 Mobile Radar (Full)
            // 4000010 Flux Pod (Full)
            // 4000011 Solar Panels (Full)
            // 4000012 Power Generator (Full)
            // 4000013 Battery Unit (Half)
            // 4000014 Missile Turret (Full)
            // 4000015 Ground Radar (Half)
            // 4000016 Mortar Turret (Half)
            // 4000017 Heavy Laser Turret (Half)
            uint[] deployables = new uint[]
            {
                4000002, // AN/TPS-1 Radar
                4000010, // Flux Pod
                4000011, // Solar Panels
                4000012, // Power Generator
                4000013, // Battery Unit
                4000014, // Missile Turret
                4000015, // Ground Radar
                4000016, // Mortar Turret
                4000017, // Heavy Laser Turret
            };

            for (int i = 0; i < deployables.Length; i++)
            {
                uint wcid = deployables[i];
                bool isFull = (wcid == 4000002 || wcid == 4000010 || wcid == 4000011 || wcid == 4000012 || wcid == 4000014);
                PalletSize pSize = isFull ? PalletSize.Full : PalletSize.Half;

                bool loaded = c20.TryLoadWcid(i, wcid, pSize);
                Assert.IsTrue(loaded, $"Deployable {wcid} must load successfully into slot {i}");
            }

            // 9 slots occupied out of 10
            int occupiedSlots = c20.Slots.Count(s => s.Occupied || s.OccupiedSubSlots != 0);
            Assert.AreEqual(9, occupiedSlots);

            // Slot 9 remains vacant
            Assert.IsFalse(c20.Slots[9].Occupied);
        }

        [TestMethod]
        public void T4_1_StowedHeightClearanceAllNineDeployables()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            float doorHeight = c20.DoorOpeningDimensions.Y; // 2.280m
            float palletHeight = 0.1397f;                  // ANSI MH1 GMA pallet

            (uint wcid, string name, float stowedH)[] catalog = new[]
            {
                (4000002u, "AN/TPS-1 Mobile Radar", 2.10f),
                (4000010u, "Flux Pod", 1.45f),
                (4000011u, "Solar Panels", 1.10f),
                (4000012u, "Power Generator", 1.60f),
                (4000013u, "Battery Unit", 1.20f),
                (4000014u, "Missile Turret", 1.25f),
                (4000015u, "Ground Radar", 1.80f),
                (4000016u, "Mortar Turret", 1.15f),
                (4000017u, "Heavy Laser Turret", 1.05f),
            };

            foreach (var item in catalog)
            {
                Assert.IsTrue(item.stowedH <= 2.14f, $"{item.name} stowed height ({item.stowedH}m) must be <= 2.14m");
                float totalHeight = item.stowedH + palletHeight;
                Assert.IsTrue(totalHeight <= doorHeight, $"{item.name} total stack height ({totalHeight:F4}m) must clear door ({doorHeight}m)");
            }
        }

        [TestMethod]
        public void T4_1_FullBayCapacityExhaustion20ft()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c20.SetDoorProgress(1.0f);

            // Fill all 10 slots with Full pallets
            for (int i = 0; i < 10; i++)
            {
                Assert.IsTrue(c20.TryLoadWcid(i, 4000010, PalletSize.Full));
            }

            // Attempting to load an 11th full pallet into nonexistent slot 10 fails
            Assert.IsFalse(c20.TryLoadWcid(10, 4000010, PalletSize.Full));

            // Attempting to load into already occupied slot fails
            Assert.IsFalse(c20.TryLoadWcid(0, 4000010, PalletSize.Full));
        }

        [TestMethod]
        public void T4_1_FullBayCapacityExhaustion40ft()
        {
            var c40 = new MockIsoContainer(IsoContainerSpecifications.Wcid40ft);
            c40.SetDoorProgress(1.0f);

            // Fill all 21 slots with Full pallets
            for (int i = 0; i < 21; i++)
            {
                Assert.IsTrue(c40.TryLoadWcid(i, 4000010, PalletSize.Full));
            }

            // Attempting to load a 22nd full pallet fails
            Assert.IsFalse(c40.TryLoadWcid(21, 4000010, PalletSize.Full));
        }

        [TestMethod]
        public void T4_1_SubSlotCollisionResistance()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c20.SetDoorProgress(1.0f);

            // Load half pallet into SubSlot 0
            Assert.IsTrue(c20.TryLoadWcid(0, 4000013, PalletSize.Half, subSlot: 0));

            // Attempting to load a Full pallet into slot 0 must fail because SubSlot 0 is occupied
            Assert.IsFalse(c20.TryLoadWcid(0, 4000010, PalletSize.Full));

            // Loading a second half pallet into SubSlot 1 succeeds
            Assert.IsTrue(c20.TryLoadWcid(0, 4000015, PalletSize.Half, subSlot: 1));

            // Slot is now completely full (both subslots occupied)
            Assert.IsFalse(c20.TryLoadWcid(0, 4000016, PalletSize.Half, subSlot: 0));
            Assert.IsFalse(c20.TryLoadWcid(0, 4000017, PalletSize.Half, subSlot: 1));
        }

        [TestMethod]
        public void T4_1_PackingRejectionWhenDoorsClosed()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c20.SetDoorProgress(0.0f); // Doors fully closed

            // Loading cargo when doors closed is rejected
            Assert.IsFalse(c20.TryLoadWcid(0, 4000010, PalletSize.Full));

            // Cracking doors to 0.50f is still rejected (< 0.80f requirement)
            c20.SetDoorProgress(0.50f);
            Assert.IsFalse(c20.TryLoadWcid(0, 4000010, PalletSize.Full));

            // Once doors reach >= 0.80f, loading succeeds
            c20.SetDoorProgress(0.85f);
            Assert.IsTrue(c20.TryLoadWcid(0, 4000010, PalletSize.Full));
        }

        [TestMethod]
        public void T4_1_UnpackSlotLifecycle()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c20.SetDoorProgress(1.0f);

            c20.TryLoadWcid(3, 4000002, PalletSize.Full);
            Assert.IsTrue(c20.Slots[3].Occupied);

            Assert.IsTrue(c20.TryUnpackSlot(3, out uint unpackedWcid));
            Assert.AreEqual(4000002u, unpackedWcid);
            Assert.IsFalse(c20.Slots[3].Occupied);

            // Unpacking an already empty slot fails
            Assert.IsFalse(c20.TryUnpackSlot(3, out _));
        }

        [TestMethod]
        public void T4_1_UnpackAllLifecycle()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft);
            c20.SetDoorProgress(1.0f);

            c20.TryLoadWcid(0, 4000002, PalletSize.Full);
            c20.TryLoadWcid(1, 4000010, PalletSize.Full);
            c20.TryLoadWcid(2, 4000011, PalletSize.Full);

            int count = c20.UnpackAll(out List<uint> unpacked);
            Assert.AreEqual(3, count);
            CollectionAssert.AreEqual(new uint[] { 4000002, 4000010, 4000011 }, unpacked);

            // All slots empty now
            Assert.AreEqual(0, c20.Slots.Count(s => s.Occupied));
        }

        [TestMethod]
        public void T4_1_CoLocatedHalfPalletsRetainBothWcidsAndEmitDualWireRecords()
        {
            var container = new IsoDeployable(IsoDeployable.Wcid20ft);
            container.SetDoorProgress(1.0f);

            // Load subslot 0: Battery Unit (4000013)
            bool loaded0 = container.TryLoadWcid(3, 4000013, PalletSize.Half, subSlot: 0);
            Assert.IsTrue(loaded0, "Battery Unit must load into slot 3 subslot 0");

            // Load subslot 1: Ground Radar (4000015)
            bool loaded1 = container.TryLoadWcid(3, 4000015, PalletSize.Half, subSlot: 1);
            Assert.IsTrue(loaded1, "Ground Radar must load into slot 3 subslot 1");

            // Verify both WCIDs are preserved simultaneously in slot 3
            var slot3 = container.Slots[3];
            Assert.AreEqual(4000013u, slot3.OccupiedWcids[0], "Slot 3 subslot 0 must retain Battery Unit WCID 4000013");
            Assert.AreEqual(4000015u, slot3.OccupiedWcids[1], "Slot 3 subslot 1 must retain Ground Radar WCID 4000015");
            Assert.AreEqual(0x03, slot3.OccupiedSubSlots, "Both subslots 0 and 1 must be marked occupied (mask 0x03)");
            Assert.IsTrue(slot3.Occupied, "Slot 3 must be marked fully occupied");
            Assert.AreEqual(PalletSize.Half, slot3.OccupiedPalletSize);

            // Verify CreateContainerStateMsg emits two distinct wire records for slot 3
            var stateMsg = container.CreateContainerStateMsg();
            var slot3WireRecords = stateMsg.Slots.Where(s => s.SlotIndex == 3).ToList();
            Assert.AreEqual(2, slot3WireRecords.Count, "State wire message must contain exactly 2 records for co-located slot 3");

            var rec0 = slot3WireRecords.First(s => s.SubSlot == 0);
            Assert.AreEqual((byte)PalletSize.Half, rec0.PalletSize);
            Assert.AreEqual(4000013u, rec0.CargoWcid);

            var rec1 = slot3WireRecords.First(s => s.SubSlot == 1);
            Assert.AreEqual((byte)PalletSize.Half, rec1.PalletSize);
            Assert.AreEqual(4000015u, rec1.CargoWcid);

            // Verify individual subslot unpacking without data loss
            Assert.IsTrue(container.TryUnpackSlot(3, out uint unpacked0, subSlot: 0));
            Assert.AreEqual(4000013u, unpacked0);
            Assert.AreEqual(0u, slot3.OccupiedWcids[0], "Subslot 0 must be cleared");
            Assert.AreEqual(4000015u, slot3.OccupiedWcids[1], "Subslot 1 must remain intact with WCID 4000015");
            Assert.AreEqual(0x02, slot3.OccupiedSubSlots, "Subslot 1 mask bit must remain active");
            Assert.IsFalse(slot3.Occupied, "Slot 3 is no longer fully occupied");

            Assert.IsTrue(container.TryUnpackSlot(3, out uint unpacked1, subSlot: 1));
            Assert.AreEqual(4000015u, unpacked1);
            Assert.AreEqual(0u, slot3.OccupiedWcids[1], "Subslot 1 must now be cleared");
            Assert.AreEqual(0x00, slot3.OccupiedSubSlots, "Slot 3 subslots mask must be 0");
            Assert.AreEqual(PalletSize.None, slot3.OccupiedPalletSize);
        }

        [TestMethod]
        public void T4_1_CoLocatedHalfPalletsUnpackAllCycle()
        {
            var container = new IsoDeployable(IsoDeployable.Wcid20ft);
            container.SetDoorProgress(1.0f);

            // Bay 0: Flux Pod (Full)
            Assert.IsTrue(container.TryLoadWcid(0, 4000010, PalletSize.Full));

            // Bay 3: Battery Unit (Half, subslot 0) & Ground Radar (Half, subslot 1)
            Assert.IsTrue(container.TryLoadWcid(3, 4000013, PalletSize.Half, subSlot: 0));
            Assert.IsTrue(container.TryLoadWcid(3, 4000015, PalletSize.Half, subSlot: 1));

            // Bay 5: Mortar Turret (Half, subslot 0) & Laser Turret (Half, subslot 1)
            Assert.IsTrue(container.TryLoadWcid(5, 4000016, PalletSize.Half, subSlot: 0));
            Assert.IsTrue(container.TryLoadWcid(5, 4000017, PalletSize.Half, subSlot: 1));

            // Unpack all 5 items
            int count = container.UnpackAll(out List<uint> unpackedWcids);
            Assert.AreEqual(5, count, "UnpackAll must recover all 5 deployables across full and shared half-bays");
            CollectionAssert.AreEquivalent(new uint[] { 4000010, 4000013, 4000015, 4000016, 4000017 }, unpackedWcids);

            // Verify all bays completely reset
            Assert.AreEqual(0, container.OccupiedFullBayCount);
            foreach (var slot in container.Slots)
            {
                Assert.IsFalse(slot.Occupied);
                Assert.AreEqual(0, slot.OccupiedSubSlots);
                Assert.AreEqual(0u, slot.OccupiedWcids[0]);
                Assert.AreEqual(0u, slot.OccupiedWcids[1]);
                Assert.AreEqual(PalletSize.None, slot.OccupiedPalletSize);
            }
        }

        [TestMethod]
        public void T4_1_PresetFob20PopulatesAllNineDeployablesWithClosedDoors()
        {
            var container = new IsoDeployable(IsoDeployable.Wcid20ft);

            // Container starts with doors closed (DoorProgress == 0.0f)
            Assert.AreEqual(0.0f, container.DoorProgress);
            Assert.AreEqual(ACE.Server.Vehicles.Deployables.ContainerDoorState.Closed, container.DoorState);

            // Load FOB20 preset with ignoreDoorState: true
            Assert.IsTrue(container.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: true)); // Flux Pod (Full)
            Assert.IsTrue(container.TryLoadWcid(1, 4000011, subSlot: 0, ignoreDoorState: true)); // Solar Panels (Full)
            Assert.IsTrue(container.TryLoadWcid(2, 4000012, subSlot: 0, ignoreDoorState: true)); // Power Generator (Full)
            Assert.IsTrue(container.TryLoadWcid(3, 4000013, subSlot: 0, ignoreDoorState: true)); // Battery Unit (Half sub 0)
            Assert.IsTrue(container.TryLoadWcid(3, 4000015, subSlot: 1, ignoreDoorState: true)); // Ground Radar (Half sub 1)
            Assert.IsTrue(container.TryLoadWcid(4, 4000014, subSlot: 0, ignoreDoorState: true)); // Missile Turret (Full)
            Assert.IsTrue(container.TryLoadWcid(5, 4000016, subSlot: 0, ignoreDoorState: true)); // Mortar Turret (Half sub 0)
            Assert.IsTrue(container.TryLoadWcid(5, 4000017, subSlot: 1, ignoreDoorState: true)); // Laser Turret (Half sub 1)
            Assert.IsTrue(container.TryLoadWcid(6, 4000002, subSlot: 0, ignoreDoorState: true)); // AN/TPS-1 Radar (Full)

            // Verify 7 full bays are occupied (out of 10)
            Assert.AreEqual(7, container.OccupiedFullBayCount, "FOB20 loadout must occupy exactly 7 full bays");

            // Doors must have remained closed during preset loading
            Assert.AreEqual(0.0f, container.DoorProgress);
            Assert.AreEqual(ACE.Server.Vehicles.Deployables.ContainerDoorState.Closed, container.DoorState);

            // Verify network wire message contains all 9 distinct slot wire items
            var wireMsg = container.CreateContainerStateMsg();
            Assert.AreEqual(9, wireMsg.Slots.Count, "Wire message must serialize all 9 stowed cargo items");

            // Verify that opening doors and unpacking recovers all 9 deployables
            container.SetDoorProgress(1.0f);
            int unpackedCount = container.UnpackAll(out List<uint> unpackedWcids);
            Assert.AreEqual(9, unpackedCount, "Must unpack all 9 FOB20 deployables cleanly");
            CollectionAssert.AreEquivalent(new uint[] { 4000010, 4000011, 4000012, 4000013, 4000015, 4000014, 4000016, 4000017, 4000002 }, unpackedWcids);
        }

        [TestMethod]
        public void T4_1_PresetFob40PopulatesAllNineDeployablesWithClosedDoors()
        {
            var container = new IsoDeployable(IsoDeployable.Wcid40ft);

            Assert.AreEqual(0.0f, container.DoorProgress);

            // Load FOB40 preset with ignoreDoorState: true
            Assert.IsTrue(container.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(1, 4000011, subSlot: 0, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(2, 4000012, subSlot: 0, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(3, 4000013, subSlot: 0, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(3, 4000015, subSlot: 1, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(4, 4000014, subSlot: 0, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(5, 4000016, subSlot: 0, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(5, 4000017, subSlot: 1, ignoreDoorState: true));
            Assert.IsTrue(container.TryLoadWcid(6, 4000002, subSlot: 0, ignoreDoorState: true));

            Assert.AreEqual(7, container.OccupiedFullBayCount, "FOB40 occupies 7 bays of 21");
            Assert.AreEqual(21, container.MaxFullSlots);

            var wireMsg = container.CreateContainerStateMsg();
            Assert.AreEqual(9, wireMsg.Slots.Count);

            container.SetDoorProgress(1.0f);
            int unpackedCount = container.UnpackAll(out List<uint> unpackedWcids);
            Assert.AreEqual(9, unpackedCount);
            CollectionAssert.AreEquivalent(new uint[] { 4000010, 4000011, 4000012, 4000013, 4000015, 4000014, 4000016, 4000017, 4000002 }, unpackedWcids);
        }

        [TestMethod]
        public void T4_1_PresetFob20RequiresIgnoreDoorStateWhenDoorsClosed()
        {
            var container = new IsoDeployable(IsoDeployable.Wcid20ft);
            Assert.AreEqual(0.0f, container.DoorProgress);

            // Without ignoreDoorState, loading cargo when doors are closed is strictly rejected
            bool loadRejected = container.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: false);
            Assert.IsFalse(loadRejected, "Interactive loading with closed doors must return false");
            Assert.AreEqual(0, container.OccupiedFullBayCount);

            // With ignoreDoorState, administrative loading succeeds
            bool loadAllowed = container.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: true);
            Assert.IsTrue(loadAllowed, "Administrative loading with ignoreDoorState: true must succeed");
            Assert.AreEqual(1, container.OccupiedFullBayCount);
        }

        [TestMethod]
        public void T4_1_TryPackDeployable_HoltburgGlobalCoordinatesHarmonization()
        {
            // Container in Holtburg: global coords gx = 13824.0, gy = 20352.0, gz = 10.0
            var cPos = Vehicle.ToPosition(13824.0, 20352.0, 10.0, Quaternion.Identity);
            var container = new IsoDeployable(IsoDeployable.BuildWeenie(4000020), new ObjectGuid(0x75001234), null, null);
            container.Location = cPos;
            container.SetDoorProgress(1.0f); // Doors must be open (DoorProgress >= 0.8)

            // 1. Deployable within 15m (e.g. 2m away along X)
            var closePos = Vehicle.ToPosition(13826.0, 20352.0, 10.0, Quaternion.Identity);
            var batteryClose = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75002001), null, null);
            batteryClose.Location = closePos;
            DeployableManager.Register(batteryClose);

            // Packing close deployable must succeed
            bool packCloseResult = container.TryPackDeployable(batteryClose.Guid.Full);
            Assert.IsTrue(packCloseResult, "Packing deployable within 15m in Holtburg must succeed");
            Assert.AreEqual(1, container.OccupiedFullBayCount, "Slot should now be occupied");

            // 2. Deployable beyond 15m (e.g. 20m away along X: 13844.0)
            var farPos = Vehicle.ToPosition(13844.0, 20352.0, 10.0, Quaternion.Identity);
            var batteryFar = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75002002), null, null);
            batteryFar.Location = farPos;
            DeployableManager.Register(batteryFar);

            // Packing far deployable must fail
            bool packFarResult = container.TryPackDeployable(batteryFar.Guid.Full);
            Assert.IsFalse(packFarResult, "Packing deployable beyond 15m in Holtburg must fail");
            Assert.AreEqual(1, container.OccupiedFullBayCount, "Occupied count should remain unchanged");

            // 3. AN/TPS-1 RadarStation within 15m (e.g. 3m away along Y: 20355.0)
            var radarClosePos = Vehicle.ToPosition(13824.0, 20355.0, 10.0, Quaternion.Identity);
            var radarWeenie = RadarStation.BuildWeenie(null, null);
            var radarClose = new RadarStation(radarWeenie, new ObjectGuid(0x75003001), null, null);
            radarClose.Location = radarClosePos;
            AirDefenseManager.RegisterStation(radarClose);

            bool packRadarCloseResult = container.TryPackDeployable(radarClose.Guid.Full);
            Assert.IsTrue(packRadarCloseResult, "Packing radar station within 15m in Holtburg must succeed");
            Assert.AreEqual(2, container.OccupiedFullBayCount, "Radar should occupy second bay");

            // 4. AN/TPS-1 RadarStation beyond 15m (e.g. 25m away along Y: 20377.0)
            var radarFarPos = Vehicle.ToPosition(13824.0, 20377.0, 10.0, Quaternion.Identity);
            var radarFar = new RadarStation(radarWeenie, new ObjectGuid(0x75003002), null, null);
            radarFar.Location = radarFarPos;
            AirDefenseManager.RegisterStation(radarFar);

            bool packRadarFarResult = container.TryPackDeployable(radarFar.Guid.Full);
            Assert.IsFalse(packRadarFarResult, "Packing radar station beyond 15m in Holtburg must fail");
            Assert.AreEqual(2, container.OccupiedFullBayCount, "Occupied count should remain unchanged");

            // Cleanup
            DeployableManager.Unregister(batteryFar.Guid.Full);
            AirDefenseManager.UnregisterStation(radarFar.Guid.Full);
        }

        #endregion

        #region Tier 5: Walkable Bridge Support (8 Tests)

        [TestMethod]
        public void T5_1_RoofWalkableSupport20ft()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(100f, 200f, 10f));

            // Query point centered directly on roof
            var support = c20.ProbeWalkableSupport(100f, 200f, 10f + 2.591f);
            Assert.IsTrue(support.Found);
            Assert.AreEqual(10.0 + 2.591, support.DeckZ, 1e-4);
            Assert.AreEqual(0.0, support.Nx, 1e-4);
            Assert.AreEqual(0.0, support.Ny, 1e-4);
            Assert.AreEqual(1.0, support.Nz, 1e-4);
            Assert.IsTrue(support.Nz >= IsoContainerSpecifications.WalkableNormalThreshold);
        }

        [TestMethod]
        public void T5_1_RoofWalkableSupport40HC()
        {
            var c40hc = new MockIsoContainer(IsoContainerSpecifications.Wcid40ftHC, new Vector3(0f, 0f, 0f));

            // High Cube roof elevation is 2.896m
            var support = c40hc.ProbeWalkableSupport(0f, 0f, 2.896f);
            Assert.IsTrue(support.Found);
            Assert.AreEqual(2.896, support.DeckZ, 1e-4);
            Assert.AreEqual(1.0, support.Nz, 1e-4);
        }

        [TestMethod]
        public void T5_1_InteriorFloorWalkableSupportWhenDoorsOpen()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(0f, 0f, 0f));
            c20.SetDoorProgress(1.0f); // Doors fully open

            // Interior floor elevation is 0.162m
            var support = c20.ProbeWalkableSupport(0f, 0f, 0.162f);
            Assert.IsTrue(support.Found);
            Assert.AreEqual(0.162, support.DeckZ, 1e-4);
            Assert.AreEqual(1.0, support.Nz, 1e-4);
        }

        [TestMethod]
        public void T5_1_InteriorFloorBlockedWhenDoorsClosedAndOutside()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(0f, 0f, 0f));
            c20.SetDoorProgress(0.0f); // Doors closed

            var support = c20.ProbeWalkableSupport(0f, 0f, 0.162f);
            Assert.IsFalse(support.Found, "Interior floor support is not accessible when doors are closed");
        }

        [TestMethod]
        public void T5_1_RampWalkableSupportWhenOpen()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(0f, 0f, 0f));
            c20.SetDoorProgress(1.0f); // Doors open

            // Ramp extends from rear (y = -3.029m) to y = -3.879m
            // Test midway down the ramp (y = -3.454m)
            float rampMidY = -3.029f - 0.425f;
            float expectedDeckZ = 0.162f * 0.5f; // half elevation drop = 0.081m

            var support = c20.ProbeWalkableSupport(0f, rampMidY, expectedDeckZ);
            Assert.IsTrue(support.Found);
            Assert.AreEqual(expectedDeckZ, (float)support.DeckZ, 1e-3f);

            // Normal must satisfy AC walkable threshold
            Assert.IsTrue(support.Nz >= IsoContainerSpecifications.WalkableNormalThreshold, $"Ramp Nz ({support.Nz}) >= 0.66417415");
            Assert.AreEqual(Math.Cos(Math.Asin(0.162 / 0.85)), support.Nz, 1e-3);
        }

        [TestMethod]
        public void T5_1_RampDisabledWhenDoorsClosed()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(0f, 0f, 0f));
            c20.SetDoorProgress(0.0f); // Doors closed

            float rampMidY = -3.029f - 0.425f;
            var support = c20.ProbeWalkableSupport(0f, rampMidY, 0.081f);
            Assert.IsFalse(support.Found, "Ramp support is disabled when doors are closed");
        }

        [TestMethod]
        public void T5_1_SupportWithContainerHeadingRotation()
        {
            // Container rotated 90 degrees (+PI/2 rad)
            // Rear was along -Y; with +PI/2 heading, rear is now along +X
            float heading = (float)(Math.PI / 2.0);
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(0f, 0f, 0f), heading);
            c20.SetDoorProgress(1.0f);

            // Roof query remains valid at rotated position
            var roofSupport = c20.ProbeWalkableSupport(0f, 0f, 2.591f);
            Assert.IsTrue(roofSupport.Found);
            Assert.AreEqual(2.591, roofSupport.DeckZ, 1e-4);

            // Interior floor query
            var floorSupport = c20.ProbeWalkableSupport(0f, 0f, 0.162f);
            Assert.IsTrue(floorSupport.Found);

            // Ramp is now at local -Y rotated by +PI/2 -> world (+3.454, 0)
            var rampSupport = c20.ProbeWalkableSupport(+3.454f, 0f, 0.081f);
            Assert.IsTrue(rampSupport.Found);
            Assert.IsTrue(rampSupport.Nz >= IsoContainerSpecifications.WalkableNormalThreshold);
        }

        [TestMethod]
        public void T5_1_ElevationToleranceCutoff()
        {
            var c20 = new MockIsoContainer(IsoContainerSpecifications.Wcid20ft, new Vector3(0f, 0f, 0f));

            // Roof is at 2.591m. Query at 2.591 + 0.60m (> 0.50m cutoff) must return false
            var supportHigh = c20.ProbeWalkableSupport(0f, 0f, 2.591f + 0.60f);
            Assert.IsFalse(supportHigh.Found);

            // Query at 2.591 - 0.60m must return false
            var supportLow = c20.ProbeWalkableSupport(0f, 0f, 2.591f - 0.60f);
            Assert.IsFalse(supportLow.Found);
        }

        [TestMethod]
        public void T5_1_VehicleColliderCache_GetBridgeSupport_WithoutCellDat_ReturnsContainerSupport()
        {
            // Verify DatManager.CellDat is uninitialized/null in this test execution
            var cellDatProp = Type.GetType("ACE.DatLoader.DatManager, ACE.DatLoader")?.GetProperty("CellDat");
            Assert.IsNull(cellDatProp?.GetValue(null), "DatManager.CellDat must be null in test harness");

            // Spawn an ISO container in Holtburg
            var container = new IsoDeployable(IsoDeployable.BuildWeenie(4000020), new ObjectGuid(0x75004001), null, null);
            container.Location = Vehicle.ToPosition(13824.0, 20352.0, 10.0, Quaternion.Identity);
            container.SetDoorProgress(1.0f);
            DeployableManager.Register(container);

            try
            {
                // Query roof walkable support at container center (x=13824, y=20352, z=10.0 + 2.591)
                // Must not throw NullReferenceException when DatManager.CellDat is null
                var support = VehicleColliderCache.GetBridgeSupport(13824.0f, 20352.0f, 12.591f);

                Assert.IsTrue(support.Found, "BridgeSupport must be found for container roof");
                Assert.AreEqual(12.591, support.DeckZ, 1e-3, "DeckZ must match container roof height");
                Assert.AreEqual(1.0, support.Nz, 1e-3, "Normal Nz must be 1.0 (flat walkable roof)");

                // Query point far away from container
                var farSupport = VehicleColliderCache.GetBridgeSupport(14000.0f, 20352.0f, 12.591f);
                Assert.IsFalse(farSupport.Found, "BridgeSupport must not be found outside container radius");
            }
            finally
            {
                DeployableManager.Unregister(container.Guid.Full);
            }
        }

        [TestMethod]
        public void TryUnpackSlot_SpawnFailure_RollsBackNonRadarFullAndHalfPalletsWithCargoState()
        {
            var prevOverride = DeployableManager.EnterWorldOverrideForTesting;
            var container = new IsoDeployable(IsoDeployable.BuildWeenie(IsoDeployable.Wcid20ft), new ObjectGuid(0x75004099u), null, null);
            container.Location = Vehicle.ToPosition(13824.0, 20352.0, 10.0, Quaternion.Identity);
            container.SetDoorProgress(1.0f);
            DeployableManager.Register(container);

            try
            {
                var fullState = new PalletCargoState { HasState = true, FuelRemaining = 123.5f };
                Assert.IsTrue(container.TryLoadWcid(0, 4000012u, PalletSize.Full, 0, ignoreDoorState: true, fullState));

                var halfState0 = new PalletCargoState { HasState = true, AmmoRemaining = 7 };
                var halfState1 = new PalletCargoState { HasState = true, EnergyStoredJoules = 456789f };
                Assert.IsTrue(container.TryLoadWcid(1, 4000016u, PalletSize.Half, 0, ignoreDoorState: true, halfState0));
                Assert.IsTrue(container.TryLoadWcid(1, 4000013u, PalletSize.Half, 1, ignoreDoorState: true, halfState1));

                Assert.IsTrue(container.TryLoadWcid(2, 4000002u, PalletSize.Full, 0, ignoreDoorState: true, null));

                DeployableManager.EnterWorldOverrideForTesting = _ => false;

                Assert.IsFalse(container.TryUnpackSlot(0, out ACE.Server.WorldObjects.WorldObject sp0));
                Assert.IsNull(sp0);
                Assert.IsTrue(container.Slots[0].Occupied);
                Assert.AreEqual(PalletSize.Full, container.Slots[0].OccupiedPalletSize);
                Assert.AreEqual(4000012u, container.Slots[0].OccupiedWcids[0]);
                Assert.IsTrue(container.Slots[0].CargoStates[0].HasState);
                Assert.AreEqual(123.5f, container.Slots[0].CargoStates[0].FuelRemaining, 1e-4f);

                Assert.IsFalse(container.TryUnpackSlot(1, out ACE.Server.WorldObjects.WorldObject sp1, 1));
                Assert.IsNull(sp1);
                Assert.IsTrue(container.Slots[1].Occupied);
                Assert.AreEqual((byte)0x03, container.Slots[1].OccupiedSubSlots);
                Assert.AreEqual(PalletSize.Half, container.Slots[1].OccupiedPalletSize);
                Assert.AreEqual(4000016u, container.Slots[1].OccupiedWcids[0]);
                Assert.AreEqual(4000013u, container.Slots[1].OccupiedWcids[1]);
                Assert.IsTrue(container.Slots[1].CargoStates[1].HasState);
                Assert.AreEqual(456789f, container.Slots[1].CargoStates[1].EnergyStoredJoules, 1e-2f);

                // Also verify half-pallet auto-select (subSlot = -1) rolls back into subSlot 0 with its state
                Assert.IsFalse(container.TryUnpackSlot(1, out ACE.Server.WorldObjects.WorldObject sp1Auto, -1));
                Assert.IsNull(sp1Auto);
                Assert.AreEqual((byte)0x03, container.Slots[1].OccupiedSubSlots);
                Assert.AreEqual(4000016u, container.Slots[1].OccupiedWcids[0]);
                Assert.AreEqual((ushort)7, container.Slots[1].CargoStates[0].AmmoRemaining);

                Assert.IsFalse(container.TryUnpackSlot(2, out ACE.Server.WorldObjects.WorldObject sp2));
                Assert.IsNull(sp2);
                Assert.AreEqual(4000002u, container.Slots[2].OccupiedWcids[0]);
            }
            finally
            {
                DeployableManager.EnterWorldOverrideForTesting = prevOverride;
                DeployableManager.Unregister(container.Guid.Full);
            }
        }

        #endregion
    }
}
