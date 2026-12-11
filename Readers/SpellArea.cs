using System;
using System.Text;

namespace BGOverlay
{
    public sealed class SpellProjectile
    {
        public SpellArea Area { get; internal set; }
        public int Hits { get; internal set; } = 1;
        public int Impact { get; internal set; }
        public bool Explosion { get; internal set; }
        public bool IgnoreCenter { get; internal set; }
        public bool Repeats { get; internal set; }
        internal int AllegianceFlags { get; set; }

        public bool AcceptsAllegiance(byte caster, byte target)
        {
            // PRO explosion flags: bit 6 enables filtering, bit 7 selects allies.
            if ((AllegianceFlags & 0x40) == 0) return true;
            bool allies = (AllegianceFlags & 0x80) != 0;
            if (caster <= 30) return allies ? target <= 30 : target >= 200;
            if (caster >= 200) return allies ? target >= 200 : target <= 30;
            bool neutral = target > 30 && target < 200;
            return allies == neutral;
        }
    }

    public sealed class SpellArea
    {
        public enum Shape { Circle, Cone, Wall, Beam }
        private readonly Shape shape;
        private readonly int radius, extent;
        private readonly bool excludeCaster;
        public Shape Kind => shape;
        public int Radius => radius;
        public int Extent => extent;
        public const int BeamHalfWidth = 26;
        public static double Facing(double vx, double vy)
        {
            const double step = Math.PI / 8;
            return Math.Round(Math.Atan2(vy, vx) / step) * step;
        }

        private SpellArea(Shape shape, int radius, int extent, bool excludeCaster)
        {
            this.shape = shape;
            this.radius = radius;
            this.extent = extent;
            this.excludeCaster = excludeCaster;
        }

        public static SpellArea FromGameIndicator(int kind, int size, int parameter)
        {
            if (size <= 0 || size > 32768) return null;
            switch (kind)
            {
                case 0: return new SpellArea(Shape.Circle, size, 0, false);
                case 1: return new SpellArea(Shape.Cone, size, Math.Max(1, Math.Min(parameter, 360)), true);
                case 2: return new SpellArea(Shape.Wall, size, Math.Abs((int)(short)parameter), false);
                default: return null;
            }
        }

        internal static SpellArea FromProjectile(byte[] pro)
        {
            if (pro == null || pro.Length < 0x30 || Encoding.ASCII.GetString(pro, 0, 8) != "PRO V1.0")
                return null;
            int type = BitConverter.ToUInt16(pro, 8);
            uint flags = BitConverter.ToUInt32(pro, 0x2C);
            if (type == 2 && (flags & 0x4000) != 0 && (flags & 2) == 0)
                return new SpellArea(Shape.Beam, 0, 0, true);
            if (type != 3 || pro.Length < 0x226 || BitConverter.ToUInt16(pro, 0x202) != 0)
                return null;
            int radius = Math.Abs((int)BitConverter.ToInt16(pro, 0x206));
            if (radius == 0) return null;
            bool cone = (BitConverter.ToUInt16(pro, 0x200) & 0x800) != 0;
            if (!cone && (flags & 2) != 0) return null; // travelling, potentially bouncing projectile
            bool excludeCaster = (pro[0xC] & 16) != 0 || cone;
            if ((flags & 0x8000) != 0)
                return new SpellArea(Shape.Wall, radius, Math.Abs((int)BitConverter.ToInt16(pro, 0x204)), excludeCaster);
            if (cone && (flags & 0x1008) != 0) return null; // special impact/falling cone origin
            return cone
                ? new SpellArea(Shape.Cone, radius, Math.Min(360, 1 + BitConverter.ToUInt16(pro, 0x224)), true)
                : new SpellArea(Shape.Circle, radius, 0, excludeCaster);
        }

        public bool Contains(int cursorX, int cursorY, int casterX, int casterY, int x, int y, bool isCaster)
        {
            if (isCaster && excludeCaster) return false;
            // Infinity Engine world pixels have a 4:3 aspect on the ground plane.
            double dx = (double)x - cursorX, dy = ((double)y - cursorY) * 4 / 3;
            if (shape == Shape.Circle) return dx * dx + dy * dy <= (double)radius * radius;
            double vx = (double)cursorX - casterX, vy = ((double)cursorY - casterY) * 4 / 3;
            double length = Math.Sqrt(vx * vx + vy * vy);
            if (length == 0) return false;
            if (shape == Shape.Beam)
            {
                double along = (dx * vx + dy * vy) / length;
                // Lined-up projectiles cover a strip about 52 world pixels wide.
                return along >= -length && along <= 0 && Math.Abs(dx * vy - dy * vx) <= BeamHalfWidth * length;
            }
            // GetDirection uses sixteen facings for cone and wall projectiles.
            double angle = Facing(vx, vy);
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            if (shape == Shape.Wall)
                return Math.Abs(dx * cos + dy * sin) <= extent && Math.Abs(dy * cos - dx * sin) <= radius;
            dx += vx;
            dy += vy;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            return distance <= radius && dx * cos + dy * sin >= distance * Math.Cos(extent * Math.PI / 360) - 1e-8;
        }
    }
}
