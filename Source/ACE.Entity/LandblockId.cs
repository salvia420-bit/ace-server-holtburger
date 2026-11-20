using System;
using ACE.Entity.Enum;

namespace ACE.Entity
{
    public struct LandblockId : IEquatable<LandblockId>
    {
        public uint Raw { get; }

        public LandblockId(uint raw)
        {
            Raw = raw;
        }

        public LandblockId(byte x, byte y)
        {
            Raw = (uint)x << 24 | (uint)y << 16;
        }

        public LandblockId(byte x, byte y, byte continent)
        {
            Raw = (uint)x << 24 | (uint)y << 16 | ((uint)(continent & 1) << 15);
        }

        public LandblockId East => new LandblockId(Convert.ToByte(LandblockX + 1), LandblockY, Continent);

        public LandblockId West => new LandblockId(Convert.ToByte(LandblockX - 1), LandblockY, Continent);

        public LandblockId North => new LandblockId(LandblockX, Convert.ToByte(LandblockY + 1), Continent);

        public LandblockId South => new LandblockId(LandblockX, Convert.ToByte(LandblockY - 1), Continent);

        public LandblockId NorthEast => new LandblockId(Convert.ToByte(LandblockX + 1), Convert.ToByte(LandblockY + 1), Continent);

        public LandblockId NorthWest => new LandblockId(Convert.ToByte(LandblockX - 1), Convert.ToByte(LandblockY + 1), Continent);

        public LandblockId SouthEast => new LandblockId(Convert.ToByte(LandblockX + 1), Convert.ToByte(LandblockY - 1), Continent);

        public LandblockId SouthWest => new LandblockId(Convert.ToByte(LandblockX - 1), Convert.ToByte(LandblockY - 1), Continent);

        public ushort Landblock => (ushort)((Raw >> 16) & 0xFFFF);

        public byte LandblockX => (byte)((Raw >> 24) & 0xFF);

        public byte LandblockY => (byte)((Raw >> 16) & 0xFF);

        public byte Continent => (Raw & 0xFFFFu) != 0xFFFFu && (Raw & 0x7FFFu) < 0x100u && (Raw & 0x8000u) != 0 ? (byte)1 : (byte)0;

        /// <summary>
        /// This is only used to calculate LandcellX and LandcellY - it has no other function.
        /// </summary>
        public ushort Landcell => (byte)((Raw & 0x3F) - 1);

        public byte LandcellX => Convert.ToByte((Landcell >> 3) & 0x7);

        public byte LandcellY => Convert.ToByte(Landcell & 0x7);

        // not sure where this logic came from, i don't think MapScope.IndoorsSmall and MapScope.IndoorsLarge was a thing?
        //public MapScope MapScope => (MapScope)((Raw & 0x0F00) >> 8);

        // just nuking this now, keeping this code here for reference
        /*public MapScope MapScope
        {
            // TODO: port the updated version of Position and Landblock from Instancing branch, get rid of this MapScope thing..
            get
            {
                var cell = Raw & 0xFFFF;

                if (cell < 0x100)
                    return MapScope.Outdoors;
                else if (cell < 0x200)
                    return MapScope.IndoorsSmall;
                else
                    return MapScope.IndoorsLarge;
            }
        }*/

        public bool Indoors => (Raw & 0x7FFF) >= 0x100;

        public static bool operator ==(LandblockId c1, LandblockId c2)
        {
            return c1.Landblock == c2.Landblock && c1.Continent == c2.Continent;
        }

        public static bool operator !=(LandblockId c1, LandblockId c2)
        {
            return !(c1 == c2);
        }

        public bool IsAdjacentTo(LandblockId block)
        {
            return (Math.Abs(this.LandblockX - block.LandblockX) <= 1 && Math.Abs(this.LandblockY - block.LandblockY) <= 1);
        }

        public LandblockId? TransitionX(int blockOffset)
        {
            var newX = LandblockX + blockOffset;
            if (newX < 0 || newX > 254)
                return null;
            else
                return new LandblockId((uint)newX << 24 | (uint)LandblockY << 16 | Raw & 0xFFFF);
        }

        public LandblockId? TransitionY(int blockOffset)
        {
            var newY = LandblockY + blockOffset;
            if (newY < 0 || newY > 254)
                return null;
            else
                return new LandblockId((uint)LandblockX << 24 | (uint)newY << 16 | Raw & 0xFFFF);
        }

        public bool Equals(LandblockId other)
        {
            return this == other;
        }

        public override bool Equals(object obj)
        {
            if (obj is LandblockId id)
                return id == this;

            return false;
        }

        public override int GetHashCode()
        {
            return (int)((Raw & 0xFFFF0000u) | ((uint)Continent << 15));
        }

        public override string ToString()
        {
            return Raw.ToString("X8");
        }
    }
}
