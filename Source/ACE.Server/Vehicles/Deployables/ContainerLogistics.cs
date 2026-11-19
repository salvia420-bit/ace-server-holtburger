using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.Vehicles.Deployables
{
    public struct PalletCargoState
    {
        public bool HasState;
        public ushort AmmoRemaining;
        public float FuelRemaining;
        public float EnergyStoredJoules;
        public float ReloadTimerS;
    }

    public readonly struct PinwheelSlotDef
    {
        public readonly int SlotIndex;
        public readonly double X;
        public readonly double Y;
        public readonly char Orient;
        public readonly double Dx;
        public readonly double Dy;

        public PinwheelSlotDef(int slotIndex, double x, double y, char orient, double dx, double dy)
        {
            SlotIndex = slotIndex;
            X = x;
            Y = y;
            Orient = orient;
            Dx = dx;
            Dy = dy;
        }
    }

    public readonly struct ContainerInteriorSpec
    {
        public readonly DeployableKind Kind;
        public readonly double Width;
        public readonly double Length;
        public readonly double HalfW;
        public readonly double HalfL;
        public readonly double FloorZ;
        public readonly int MaxFull;
        public readonly int MaxHalf;

        public ContainerInteriorSpec(DeployableKind kind, double width, double length, double halfW, double halfL, double floorZ, int maxFull, int maxHalf)
        {
            Kind = kind;
            Width = width;
            Length = length;
            HalfW = halfW;
            HalfL = halfL;
            FloorZ = floorZ;
            MaxFull = maxFull;
            MaxHalf = maxHalf;
        }
    }

    public struct SlotBox
    {
        public int SlotIndex;
        public int SubSlot;
        public PalletSize PalletSize;
        public uint CargoWcid;
        public double X;
        public double Y;
        public double Dx;
        public double Dy;
        public char Orient;
        public double X0;
        public double X1;
        public double Y0;
        public double Y1;
    }

    public readonly struct SlotRef : IEquatable<SlotRef>
    {
        public readonly int SlotIndex;
        public readonly int SubSlot;

        public SlotRef(int slotIndex, int subSlot)
        {
            SlotIndex = slotIndex;
            SubSlot = subSlot;
        }

        public bool Equals(SlotRef other) => SlotIndex == other.SlotIndex && SubSlot == other.SubSlot;
        public override bool Equals(object obj) => obj is SlotRef other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SlotIndex, SubSlot);
    }

    public readonly struct CorridorReachabilityResult
    {
        public readonly bool Reachable;
        public readonly int? BlockedBySlotIndex;
        public readonly int? BlockedBySubSlot;
        public readonly IReadOnlyList<SlotRef> BlockedBy;
        public readonly string Reason;

        public CorridorReachabilityResult(
            bool reachable,
            int? blockedBySlotIndex,
            int? blockedBySubSlot,
            IReadOnlyList<SlotRef> blockedBy,
            string reason = null)
        {
            Reachable = reachable;
            BlockedBySlotIndex = blockedBySlotIndex;
            BlockedBySubSlot = blockedBySubSlot;
            BlockedBy = blockedBy ?? Array.Empty<SlotRef>();
            Reason = reason;
        }
    }

    public sealed class ReachableSlotEntry
    {
        public int SlotIndex { get; init; }
        public int SubSlot { get; init; }
        public PalletSize PalletSize { get; init; }
        public uint CargoWcid { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double Dx { get; init; }
        public double Dy { get; init; }
        public char Orient { get; init; }
        public bool Reachable { get; init; }
        public int? BlockedBySlotIndex { get; init; }
        public int? BlockedBySubSlot { get; init; }
        public IReadOnlyList<SlotRef> BlockedBy { get; init; }
    }

    public sealed class ReachableSlotListResult
    {
        public List<ReachableSlotEntry> Reachable { get; } = new List<ReachableSlotEntry>();
        public List<ReachableSlotEntry> Blocked { get; } = new List<ReachableSlotEntry>();
        public List<ReachableSlotEntry> All { get; } = new List<ReachableSlotEntry>();
    }

    /// <summary>
    /// Pure deterministic ISO 668 / ISO 6780 / ISO 3691-5 container interior LIFO pinwheel solver.
    /// 1:1 parity twin of holtburger-web scene3d/vehicle/container_logistics.js.
    /// </summary>
    public static class ContainerLogistics
    {
        public const double GmaFullWidth = 1.2192;
        public const double GmaHalfWidth = 0.6096;
        public const double GmaDepth = 1.0160;
        public const double GmaHeight = 0.1397;
        public const double HalfOffsetM = 0.3048;

        public const double PalletJackWidth = 0.685;
        public const double PalletJackForkLength = 1.150;
        public const double PalletJackBladeWidth = 0.160;
        public const double ForkLoweredZ = 0.085;
        public const double ForkRaisedZ = 0.200;
        public const double Wheelbase = 1.18;
        public const double MaxTillerRad = 1.65;
        public const double AssistMaxDistM = 0.55;
        public const double AssistMaxYawDeg = 28.0;
        public const double AssistMaxYawRad = 28.0 * Math.PI / 180.0;

        public const double Eps = 1e-4;

        public static readonly HashSet<uint> HalfPalletWcids = new HashSet<uint> { 4000013, 4000015, 4000016, 4000017 };

        public static readonly ContainerInteriorSpec Spec20ft = new ContainerInteriorSpec(
            DeployableKind.IsoContainer20, 2.352, 5.898, 1.176, 2.949, 0.162, 10, 20);
        public static readonly ContainerInteriorSpec Spec40ft = new ContainerInteriorSpec(
            DeployableKind.IsoContainer40, 2.352, 12.032, 1.176, 6.016, 0.162, 21, 42);
        public static readonly ContainerInteriorSpec Spec40HC = new ContainerInteriorSpec(
            DeployableKind.IsoContainer40HC, 2.352, 12.032, 1.176, 6.016, 0.162, 21, 42);

        public static readonly PinwheelSlotDef[] PinwheelSlots20 = new[]
        {
            new PinwheelSlotDef(0, -0.5080, +2.3889, 'X', 1.2192, 1.0160),
            new PinwheelSlotDef(1, +0.6096, +2.2873, 'Y', 1.0160, 1.2192),
            new PinwheelSlotDef(2, +0.5080, +1.1697, 'X', 1.2192, 1.0160),
            new PinwheelSlotDef(3, -0.6096, +1.2713, 'Y', 1.0160, 1.2192),
            new PinwheelSlotDef(4, -0.5080, +0.1016, 'X', 1.2192, 1.0160),
            new PinwheelSlotDef(5, +0.6096, -0.0000, 'Y', 1.0160, 1.2192),
            new PinwheelSlotDef(6, +0.5080, -1.1176, 'X', 1.2192, 1.0160),
            new PinwheelSlotDef(7, -0.6096, -1.0160, 'Y', 1.0160, 1.2192),
            new PinwheelSlotDef(8, -0.5080, -2.2873, 'Y', 1.0160, 1.2192),
            new PinwheelSlotDef(9, +0.5080, -2.2873, 'Y', 1.0160, 1.2192),
        };

        public static readonly PinwheelSlotDef[] PinwheelSlots40 = BuildSlots40();

        static PinwheelSlotDef[] BuildSlots40()
        {
            var list = new List<PinwheelSlotDef>(21);
            var quadCenters = new[] { +4.8768, +2.6416, +0.4064, -1.8288 };
            for (int q = 0; q < quadCenters.Length; q++)
            {
                double yc = quadCenters[q];
                list.Add(new PinwheelSlotDef(4 * q + 0, -0.5080, yc + 0.6096, 'X', 1.2192, 1.0160));
                list.Add(new PinwheelSlotDef(4 * q + 1, +0.6096, yc + 0.5080, 'Y', 1.0160, 1.2192));
                list.Add(new PinwheelSlotDef(4 * q + 2, +0.5080, yc - 0.6096, 'X', 1.2192, 1.0160));
                list.Add(new PinwheelSlotDef(4 * q + 3, -0.6096, yc - 0.5080, 'Y', 1.0160, 1.2192));
            }
            list.Add(new PinwheelSlotDef(16, -0.5368, -3.4544, 'X', 1.2192, 1.0160));
            list.Add(new PinwheelSlotDef(17, -0.5368, -4.4704, 'X', 1.2192, 1.0160));
            list.Add(new PinwheelSlotDef(18, -0.5368, -5.4864, 'X', 1.2192, 1.0160));
            list.Add(new PinwheelSlotDef(19, +0.6384, -3.5560, 'Y', 1.0160, 1.2192));
            list.Add(new PinwheelSlotDef(20, +0.6384, -4.7752, 'Y', 1.0160, 1.2192));
            return list.ToArray();
        }

        public static bool ResolveSpec(DeployableKind kind, out ContainerInteriorSpec interior, out PinwheelSlotDef[] slots) =>
            ResolveSpec((uint)kind, out interior, out slots);

        public static bool ResolveSpec(uint kindOrWcid, out ContainerInteriorSpec interior, out PinwheelSlotDef[] slots)
        {
            if (kindOrWcid == (uint)DeployableKind.IsoContainer20 || kindOrWcid == IsoContainerDeployable.Wcid20ft || kindOrWcid == 20)
            {
                interior = Spec20ft;
                slots = PinwheelSlots20;
                return true;
            }
            if (kindOrWcid == (uint)DeployableKind.IsoContainer40 || kindOrWcid == IsoContainerDeployable.Wcid40ft || kindOrWcid == 40)
            {
                interior = Spec40ft;
                slots = PinwheelSlots40;
                return true;
            }
            if (kindOrWcid == (uint)DeployableKind.IsoContainer40HC || kindOrWcid == IsoContainerDeployable.Wcid40ftHC)
            {
                interior = Spec40HC;
                slots = PinwheelSlots40;
                return true;
            }
            interior = default;
            slots = null;
            return false;
        }

        public static SlotBox GetSlotSubBox(in PinwheelSlotDef slotDef, PalletSize palletSize, int subSlot = 0)
        {
            if (palletSize != PalletSize.Half)
            {
                double hxFull = slotDef.Dx * 0.5;
                double hyFull = slotDef.Dy * 0.5;
                return new SlotBox
                {
                    SlotIndex = slotDef.SlotIndex,
                    SubSlot = 0,
                    PalletSize = PalletSize.Full,
                    X = slotDef.X,
                    Y = slotDef.Y,
                    Dx = slotDef.Dx,
                    Dy = slotDef.Dy,
                    Orient = slotDef.Orient,
                    X0 = slotDef.X - hxFull,
                    X1 = slotDef.X + hxFull,
                    Y0 = slotDef.Y - hyFull,
                    Y1 = slotDef.Y + hyFull,
                };
            }

            int sub = subSlot == 1 ? 1 : 0;
            double off = sub == 1 ? HalfOffsetM : -HalfOffsetM;
            double cx;
            double cy;
            double dx;
            double dy;
            if (slotDef.Orient == 'Y')
            {
                // +90 deg CCW rotation maps local (off, 0) -> (0, off)
                cx = slotDef.X;
                cy = slotDef.Y + off;
                dx = GmaDepth;     // 1.0160
                dy = GmaHalfWidth; // 0.6096
            }
            else
            {
                cx = slotDef.X + off;
                cy = slotDef.Y;
                dx = GmaHalfWidth; // 0.6096
                dy = GmaDepth;     // 1.0160
            }

            double hx = dx * 0.5;
            double hy = dy * 0.5;
            return new SlotBox
            {
                SlotIndex = slotDef.SlotIndex,
                SubSlot = sub,
                PalletSize = PalletSize.Half,
                X = cx,
                Y = cy,
                Dx = dx,
                Dy = dy,
                Orient = slotDef.Orient,
                X0 = cx - hx,
                X1 = cx + hx,
                Y0 = cy - hy,
                Y1 = cy + hy,
            };
        }

        public static List<SlotBox> ExtractOccupiedBoxes(IsoContainerDeployable container)
        {
            var boxes = new List<SlotBox>();
            if (container == null) return boxes;
            if (!ResolveSpec(container.Kind, out _, out var slotDefs)) return boxes;

            foreach (var s in container.Slots)
            {
                if (s.SlotIndex < 0 || s.SlotIndex >= slotDefs.Length) continue;
                if (!s.Occupied && s.OccupiedSubSlots == 0) continue;

                var def = slotDefs[s.SlotIndex];
                if (s.OccupiedPalletSize == PalletSize.Full)
                {
                    var box = GetSlotSubBox(in def, PalletSize.Full, 0);
                    box.CargoWcid = s.OccupiedWcids[0];
                    boxes.Add(box);
                }
                else if (s.OccupiedPalletSize == PalletSize.Half)
                {
                    for (int sub = 0; sub <= 1; sub++)
                    {
                        if ((s.OccupiedSubSlots & (1 << sub)) != 0)
                        {
                            var box = GetSlotSubBox(in def, PalletSize.Half, sub);
                            box.CargoWcid = s.OccupiedWcids[sub];
                            boxes.Add(box);
                        }
                    }
                }
            }
            return boxes;
        }

        public static CorridorReachabilityResult EvaluateCorridorFromDoor(
            in SlotBox targetBox,
            IReadOnlyList<SlotBox> obstacleBoxes,
            double halfW = 1.176)
        {
            var blockers = new Dictionary<SlotRef, SlotBox>();
            void AddBlocker(in SlotBox b)
            {
                var key = new SlotRef(b.SlotIndex, b.SubSlot);
                if (!blockers.ContainsKey(key))
                    blockers[key] = b;
            }

            var frontObstacles = new List<SlotBox>();
            if (obstacleBoxes != null)
            {
                for (int i = 0; i < obstacleBoxes.Count; i++)
                {
                    var b = obstacleBoxes[i];
                    if (b.SlotIndex == targetBox.SlotIndex && b.SubSlot == targetBox.SubSlot)
                        continue;

                    if (b.Y0 < targetBox.Y0 - Eps)
                    {
                        frontObstacles.Add(b);
                        double overlapX = Math.Min(targetBox.X1, b.X1) - Math.Max(targetBox.X0, b.X0);
                        if (overlapX > Eps)
                            AddBlocker(in b);
                    }
                }
            }

            double requiredWidth = Math.Max(targetBox.Dx, PalletJackWidth);
            for (int i = 0; i < frontObstacles.Count; i++)
            {
                var b = frontObstacles[i];
                if (blockers.ContainsKey(new SlotRef(b.SlotIndex, b.SubSlot)))
                    continue;

                double leftWall = -halfW;
                double rightWall = halfW;
                SlotBox? leftBlocker = null;
                SlotBox? rightBlocker = null;

                for (int j = 0; j < frontObstacles.Count; j++)
                {
                    var o = frontObstacles[j];
                    double overlapY = Math.Min(b.Y1, o.Y1) - Math.Max(b.Y0, o.Y0);
                    if (overlapY <= Eps)
                        continue;

                    if (o.X1 <= targetBox.X0 + Eps && o.X1 > leftWall)
                    {
                        leftWall = o.X1;
                        leftBlocker = o;
                    }
                    if (o.X0 >= targetBox.X1 - Eps && o.X0 < rightWall)
                    {
                        rightWall = o.X0;
                        rightBlocker = o;
                    }
                }

                if (rightWall - leftWall < requiredWidth - Eps)
                {
                    if (leftBlocker.HasValue && rightBlocker.HasValue)
                    {
                        double dLeft = targetBox.X0 - leftBlocker.Value.X1;
                        double dRight = rightBlocker.Value.X0 - targetBox.X1;
                        var chosen = dLeft <= dRight ? leftBlocker.Value : rightBlocker.Value;
                        AddBlocker(in chosen);
                    }
                    else if (leftBlocker.HasValue)
                    {
                        var chosen = leftBlocker.Value;
                        AddBlocker(in chosen);
                    }
                    else if (rightBlocker.HasValue)
                    {
                        var chosen = rightBlocker.Value;
                        AddBlocker(in chosen);
                    }
                    else
                    {
                        AddBlocker(in b);
                    }
                }
            }

            var sorted = blockers.Values
                .OrderBy(a => a.Y0)
                .ThenBy(a => a.SlotIndex)
                .ThenBy(a => a.SubSlot)
                .ToList();

            var refs = sorted.Select(b => new SlotRef(b.SlotIndex, b.SubSlot)).ToArray();
            return new CorridorReachabilityResult(
                reachable: sorted.Count == 0,
                blockedBySlotIndex: sorted.Count > 0 ? sorted[0].SlotIndex : null,
                blockedBySubSlot: sorted.Count > 0 ? sorted[0].SubSlot : null,
                blockedBy: refs,
                reason: sorted.Count == 0 ? null : "blocked");
        }

        public static ReachableSlotListResult ComputeReachableUnloadSlots(IsoContainerDeployable container)
        {
            var res = new ReachableSlotListResult();
            if (container == null || !ResolveSpec(container.Kind, out var interior, out _))
                return res;
            return ComputeReachableUnloadSlots(container.Kind, ExtractOccupiedBoxes(container));
        }

        public static ReachableSlotListResult ComputeReachableUnloadSlots(DeployableKind containerKind, IReadOnlyList<SlotBox> occupiedBoxes)
        {
            var result = new ReachableSlotListResult();
            if (!ResolveSpec(containerKind, out var interior, out _))
                return result;
            if (occupiedBoxes == null)
                return result;

            for (int i = 0; i < occupiedBoxes.Count; i++)
            {
                var item = occupiedBoxes[i];
                var corr = EvaluateCorridorFromDoor(in item, occupiedBoxes, interior.HalfW);
                var entry = new ReachableSlotEntry
                {
                    SlotIndex = item.SlotIndex,
                    SubSlot = item.SubSlot,
                    PalletSize = item.PalletSize,
                    CargoWcid = item.CargoWcid,
                    X = item.X,
                    Y = item.Y,
                    Dx = item.Dx,
                    Dy = item.Dy,
                    Orient = item.Orient,
                    Reachable = corr.Reachable,
                    BlockedBySlotIndex = corr.BlockedBySlotIndex,
                    BlockedBySubSlot = corr.BlockedBySubSlot,
                    BlockedBy = corr.BlockedBy,
                };
                result.All.Add(entry);
                if (corr.Reachable) result.Reachable.Add(entry);
                else result.Blocked.Add(entry);
            }

            static int ByShallowFirst(ReachableSlotEntry a, ReachableSlotEntry b)
            {
                int cmp = a.Y.CompareTo(b.Y);
                if (cmp != 0) return cmp;
                cmp = a.SlotIndex.CompareTo(b.SlotIndex);
                return cmp != 0 ? cmp : a.SubSlot.CompareTo(b.SubSlot);
            }

            result.Reachable.Sort(ByShallowFirst);
            result.Blocked.Sort(ByShallowFirst);
            result.All.Sort(ByShallowFirst);
            return result;
        }

        public static ReachableSlotListResult ComputeReachableLoadSlots(IsoContainerDeployable container, PalletSize palletSize)
        {
            if (container == null) return new ReachableSlotListResult();
            return ComputeReachableLoadSlots(container.Kind, ExtractOccupiedBoxes(container), palletSize);
        }

        public static ReachableSlotListResult ComputeReachableLoadSlots(DeployableKind containerKind, IReadOnlyList<SlotBox> occupiedBoxes, PalletSize palletSize)
        {
            var result = new ReachableSlotListResult();
            if (!ResolveSpec(containerKind, out var interior, out var slotDefs))
                return result;
            if (palletSize != PalletSize.Full && palletSize != PalletSize.Half)
                return result;

            var fullSet = new HashSet<int>();
            var halfMap = new Dictionary<int, HashSet<int>>();
            if (occupiedBoxes != null)
            {
                for (int i = 0; i < occupiedBoxes.Count; i++)
                {
                    var o = occupiedBoxes[i];
                    if (o.PalletSize == PalletSize.Full)
                    {
                        fullSet.Add(o.SlotIndex);
                    }
                    else if (o.PalletSize == PalletSize.Half)
                    {
                        if (!halfMap.TryGetValue(o.SlotIndex, out var set))
                        {
                            set = new HashSet<int>();
                            halfMap[o.SlotIndex] = set;
                        }
                        set.Add(o.SubSlot);
                    }
                }
            }

            bool wantHalf = palletSize == PalletSize.Half;
            var candidates = new List<SlotBox>();
            for (int i = 0; i < slotDefs.Length; i++)
            {
                var def = slotDefs[i];
                if (fullSet.Contains(def.SlotIndex))
                    continue;
                halfMap.TryGetValue(def.SlotIndex, out var subs);
                if (!wantHalf)
                {
                    if (subs != null && subs.Count > 0)
                        continue;
                    candidates.Add(GetSlotSubBox(in def, PalletSize.Full, 0));
                }
                else
                {
                    for (int sub = 0; sub <= 1; sub++)
                    {
                        if (subs != null && subs.Contains(sub))
                            continue;
                        candidates.Add(GetSlotSubBox(in def, PalletSize.Half, sub));
                    }
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                var cand = candidates[i];
                var corr = EvaluateCorridorFromDoor(in cand, occupiedBoxes, interior.HalfW);
                var entry = new ReachableSlotEntry
                {
                    SlotIndex = cand.SlotIndex,
                    SubSlot = cand.SubSlot,
                    PalletSize = cand.PalletSize,
                    X = cand.X,
                    Y = cand.Y,
                    Dx = cand.Dx,
                    Dy = cand.Dy,
                    Orient = cand.Orient,
                    Reachable = corr.Reachable,
                    BlockedBySlotIndex = corr.BlockedBySlotIndex,
                    BlockedBySubSlot = corr.BlockedBySubSlot,
                    BlockedBy = corr.BlockedBy,
                };
                result.All.Add(entry);
                if (corr.Reachable) result.Reachable.Add(entry);
                else result.Blocked.Add(entry);
            }

            // Deepest-first (+Y -> -Y) for back-to-front loading order
            static int ByDeepestFirst(ReachableSlotEntry a, ReachableSlotEntry b)
            {
                int cmp = b.Y.CompareTo(a.Y);
                if (cmp != 0) return cmp;
                cmp = a.SlotIndex.CompareTo(b.SlotIndex);
                return cmp != 0 ? cmp : b.SubSlot.CompareTo(a.SubSlot);
            }

            result.Reachable.Sort(ByDeepestFirst);
            result.Blocked.Sort(ByDeepestFirst);
            result.All.Sort(ByDeepestFirst);
            return result;
        }

        public static CorridorReachabilityResult IsSlotReachableForUnload(IsoContainerDeployable container, int slotIndex, int subSlot = 0)
        {
            if (container == null)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_container");
            return IsSlotReachableForUnload(container.Kind, ExtractOccupiedBoxes(container), slotIndex, subSlot);
        }

        public static CorridorReachabilityResult IsSlotReachableForUnload(
            DeployableKind containerKind,
            IReadOnlyList<SlotBox> occupiedBoxes,
            int slotIndex,
            int subSlot = 0)
        {
            if (!ResolveSpec(containerKind, out var interior, out var slotDefs))
                return new CorridorReachabilityResult(false, null, null, null, "invalid_container");
            if (slotIndex < 0 || slotIndex >= slotDefs.Length)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_slot");
            if (subSlot < 0 || subSlot > 1)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_subslot");

            if (occupiedBoxes == null)
                return new CorridorReachabilityResult(false, null, null, null, "slot_empty");

            bool foundSlot = false;
            SlotBox? target = null;
            for (int i = 0; i < occupiedBoxes.Count; i++)
            {
                var o = occupiedBoxes[i];
                if (o.SlotIndex != slotIndex) continue;
                foundSlot = true;
                if (o.PalletSize == PalletSize.Full)
                {
                    if (subSlot != 0)
                        return new CorridorReachabilityResult(false, null, null, null, "invalid_subslot");
                    target = o;
                    break;
                }
                if (o.SubSlot == subSlot)
                {
                    target = o;
                    break;
                }
            }

            if (!target.HasValue)
                return new CorridorReachabilityResult(false, null, null, null, foundSlot ? "slot_empty" : "slot_empty");

            var t = target.Value;
            return EvaluateCorridorFromDoor(in t, occupiedBoxes, interior.HalfW);
        }

        public static CorridorReachabilityResult IsSlotReachableForLoad(
            IsoContainerDeployable container,
            int slotIndex,
            int subSlot,
            PalletSize palletSize)
        {
            if (container == null)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_container");
            return IsSlotReachableForLoad(container.Kind, ExtractOccupiedBoxes(container), slotIndex, subSlot, palletSize);
        }

        public static CorridorReachabilityResult IsSlotReachableForLoad(
            DeployableKind containerKind,
            IReadOnlyList<SlotBox> occupiedBoxes,
            int slotIndex,
            int subSlot,
            PalletSize palletSize)
        {
            if (!ResolveSpec(containerKind, out var interior, out var slotDefs))
                return new CorridorReachabilityResult(false, null, null, null, "invalid_container");
            if (slotIndex < 0 || slotIndex >= slotDefs.Length)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_slot");
            if (subSlot < 0 || subSlot > 1)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_subslot");
            if (palletSize != PalletSize.Full && palletSize != PalletSize.Half)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_pallet_size");
            if (palletSize == PalletSize.Full && subSlot != 0)
                return new CorridorReachabilityResult(false, null, null, null, "invalid_subslot");

            if (occupiedBoxes != null)
            {
                int? firstHalfSub = null;
                for (int i = 0; i < occupiedBoxes.Count; i++)
                {
                    var o = occupiedBoxes[i];
                    if (o.SlotIndex != slotIndex) continue;
                    if (o.PalletSize == PalletSize.Full)
                    {
                        return new CorridorReachabilityResult(
                            false, slotIndex, 0, new[] { new SlotRef(slotIndex, 0) }, "slot_occupied");
                    }
                    if (o.PalletSize == PalletSize.Half)
                    {
                        if (palletSize == PalletSize.Full)
                        {
                            if (!firstHalfSub.HasValue || o.SubSlot < firstHalfSub.Value)
                                firstHalfSub = o.SubSlot;
                        }
                        else if (o.SubSlot == subSlot)
                        {
                            return new CorridorReachabilityResult(
                                false, slotIndex, subSlot, new[] { new SlotRef(slotIndex, subSlot) }, "slot_occupied");
                        }
                    }
                }
                if (firstHalfSub.HasValue)
                {
                    return new CorridorReachabilityResult(
                        false, slotIndex, firstHalfSub.Value, new[] { new SlotRef(slotIndex, firstHalfSub.Value) }, "slot_occupied");
                }
            }

            var cand = GetSlotSubBox(in slotDefs[slotIndex], palletSize, palletSize == PalletSize.Half ? subSlot : 0);
            return EvaluateCorridorFromDoor(in cand, occupiedBoxes, interior.HalfW);
        }
    }
}
