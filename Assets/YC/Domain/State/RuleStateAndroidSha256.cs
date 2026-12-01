#if UNITY_ANDROID && ENABLE_IL2CPP && !UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace YC.Domain.State
{
    internal sealed class RuleStateAndroidSha256 : SHA256
    {
        internal sealed class ProviderFailure : CryptographicException
        {
            internal ProviderFailure(string operation) : base("Android SHA-256 调用失败：" + operation) { }
        }

        private static int failed;
        private readonly DigestHandle digest;

        private RuleStateAndroidSha256(IntPtr value)
        {
            digest = new DigestHandle(value);
            HashSizeValue = 256;
        }

        internal static SHA256 TryCreate()
        {
            if (Volatile.Read(ref failed) != 0) return null;
            try
            {
                var value = YC_RuleDigest_Create();
                return value == IntPtr.Zero ? null : new RuleStateAndroidSha256(value);
            }
            catch (Exception error) when (error is DllNotFoundException || error is EntryPointNotFoundException)
            {
                Disable();
                return null;
            }
        }

        internal static void Disable() => Interlocked.Exchange(ref failed, 1);

        // 仅在同步摘要作用域内持有一次附着，JNI 调用仍可在需要时各自附着。
        internal static DigestThreadScope AttachForDigest()
        {
            if (Volatile.Read(ref failed) == 0)
                try { return new DigestThreadScope(YC_RuleDigest_AttachThread() == 1); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            return default;
        }

        internal readonly struct DigestThreadScope : IDisposable
        {
            private readonly bool ownsAttachment;
            internal DigestThreadScope(bool ownsAttachment) { this.ownsAttachment = ownsAttachment; }
            public void Dispose()
            {
                if (ownsAttachment) YC_RuleDigest_DetachThread();
            }
        }

        public override void Initialize()
        {
            if (YC_RuleDigest_Reset(digest) == 0) throw new ProviderFailure("reset");
        }

        protected override void HashCore(byte[] array, int offset, int count)
        {
            if (count == 0) return;
            using var diagnostic = GameStateCloneService.MeasureDiagnostic("rule.digest.sha256.android");
            var pin = GCHandle.Alloc(array, GCHandleType.Pinned);
            try
            {
                if (YC_RuleDigest_Update(digest, IntPtr.Add(pin.AddrOfPinnedObject(), offset), count) == 0)
                    throw new ProviderFailure("update");
            }
            finally { pin.Free(); }
        }

        protected override byte[] HashFinal()
        {
            var result = new byte[32];
            if (YC_RuleDigest_Finish(digest, result) == 0) throw new ProviderFailure("digest");
            return result;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) digest.Dispose();
            base.Dispose(disposing);
        }

        private sealed class DigestHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal DigestHandle(IntPtr value) : base(true) { SetHandle(value); }
            protected override bool ReleaseHandle() => YC_RuleDigest_Destroy(handle) != 0;
        }

        [DllImport("__Internal")] private static extern int YC_RuleDigest_AttachThread();
        [DllImport("__Internal")] private static extern void YC_RuleDigest_DetachThread();
        [DllImport("__Internal")] private static extern IntPtr YC_RuleDigest_Create();
        [DllImport("__Internal")] private static extern int YC_RuleDigest_Update(DigestHandle digest, IntPtr input, int count);
        [DllImport("__Internal")] private static extern int YC_RuleDigest_Finish(DigestHandle digest, [Out] byte[] output);
        [DllImport("__Internal")] private static extern int YC_RuleDigest_Reset(DigestHandle digest);
        [DllImport("__Internal")] private static extern int YC_RuleDigest_Destroy(IntPtr digest);
    }
}
#endif
