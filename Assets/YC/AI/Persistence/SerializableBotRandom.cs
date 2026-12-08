using System;

namespace YC.AI.Persistence
{
    /// <summary>
    /// 确定性、可无损序列化内部 64-bit 状态的 PRNG（兼容 System.Random 接口）。
    /// 确保本地/联机存读档与断线恢复后采样序列与原局逐比特一致，消除 new Random(seed + n) 漂移。
    /// </summary>
    [Serializable]
    public sealed class SerializableBotRandom : Random
    {
        public const ulong DefaultSeedState = 0x9E3779B97F4A7C15UL;

        public ulong State { get; private set; }

        public SerializableBotRandom(int seed)
            : base(seed)
        {
            State = MixSeed((ulong)(long)seed);
        }

        private SerializableBotRandom(ulong rawState)
            : base(unchecked((int)(rawState & 0x7FFFFFFFUL)))
        {
            State = rawState == 0UL ? DefaultSeedState : rawState;
        }

        public static SerializableBotRandom FromRawState(ulong rawState, int fallbackSeed)
        {
            return rawState != 0UL ? new SerializableBotRandom(rawState) : new SerializableBotRandom(fallbackSeed);
        }

        public ulong NextUInt64()
        {
            ulong z = unchecked(State += 0x9E3779B97F4A7C15UL);
            if (State == 0UL) State = DefaultSeedState;
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
            return z ^ (z >> 31);
        }

        protected override double Sample()
        {
            return (NextUInt64() >> 11) * (1.0 / (1UL << 53));
        }

        public override int Next()
        {
            return (int)(NextUInt64() % (ulong)int.MaxValue);
        }

        public override int Next(int maxValue)
        {
            if (maxValue < 0) throw new ArgumentOutOfRangeException(nameof(maxValue));
            if (maxValue <= 1) return 0;
            return (int)(NextUInt64() % (ulong)maxValue);
        }

        public override int Next(int minValue, int maxValue)
        {
            if (minValue > maxValue) throw new ArgumentOutOfRangeException(nameof(minValue));
            long range = (long)maxValue - minValue;
            if (range <= 1) return minValue;
            return (int)(minValue + (long)(NextUInt64() % (ulong)range));
        }

        public override double NextDouble()
        {
            return Sample();
        }

        public override void NextBytes(byte[] buffer)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            int i = 0;
            while (i < buffer.Length)
            {
                ulong v = NextUInt64();
                for (int b = 0; b < 8 && i < buffer.Length; b++, i++)
                {
                    buffer[i] = (byte)((v >> (b * 8)) & 0xFF);
                }
            }
        }

        private static ulong MixSeed(ulong s)
        {
            ulong z = unchecked(s + 0x9E3779B97F4A7C15UL);
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
            z ^= z >> 31;
            return z == 0UL ? DefaultSeedState : z;
        }
    }
}
