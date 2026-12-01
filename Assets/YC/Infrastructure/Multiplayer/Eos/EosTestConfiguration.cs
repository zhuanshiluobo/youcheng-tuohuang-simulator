#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Epic.OnlineServices;
using Epic.OnlineServices.Platform;
using Newtonsoft.Json;

namespace YC.Infrastructure.Multiplayer
{
    internal sealed class EosTestConfiguration
    {
        public string ProductName { get; set; }
        public string ProductId { get; set; }
        public string SandboxId { get; set; }
        public string DeploymentId { get; set; }
        public string ClientId { get; set; }
#if UNITY_ANDROID && !UNITY_EDITOR
        [JsonProperty] public string ClientSecret { get; set; }
#else
        public string ClientSecretDpapi { get; set; }
#endif

        public static EosTestConfiguration Load()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            using var apk = System.IO.Compression.ZipFile.OpenRead(UnityEngine.Application.dataPath);
            var entry = apk.GetEntry("assets/EOS/crossplay.json") ?? throw new InvalidDataException("安装包缺少 EOS 配置。");
            using var input = new StreamReader(entry.Open());
            var json = input.ReadToEnd();
#else
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NoMadCity", "EOS", "Crossplay-Test.json");
            if (!File.Exists(path)) throw new FileNotFoundException("缺少本机 EOS 测试配置。", path);
            var json = File.ReadAllText(path);
#endif
            EosTestConfiguration value;
            try { value = JsonConvert.DeserializeObject<EosTestConfiguration>(json); }
            catch (JsonException) { throw new InvalidDataException("EOS 测试配置 JSON 无效。"); }
            if (value == null || string.IsNullOrWhiteSpace(value.ProductName) || string.IsNullOrWhiteSpace(value.ProductId)
                || string.IsNullOrWhiteSpace(value.SandboxId) || string.IsNullOrWhiteSpace(value.DeploymentId)
                || string.IsNullOrWhiteSpace(value.ClientId) || string.IsNullOrWhiteSpace(value.SecretValue))
                throw new InvalidDataException("EOS 测试配置缺少产品名或客户端凭证。");
            return value;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private string SecretValue => ClientSecret;
#else
        private string SecretValue => ClientSecretDpapi;
#endif

        public PlatformInterface CreatePlatform()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            var secret = new Utf8String(ClientSecret);
#else
            var secret = DecryptSecret(ClientSecretDpapi);
#endif
            try
            {
                var options = new Options
                {
                    ProductId = ProductId, DeploymentId = DeploymentId, SandboxId = SandboxId,
                    ClientCredentials = new ClientCredentials { ClientId = ClientId, ClientSecret = secret },
                    Flags = PlatformFlags.DisableOverlay,
#if UNITY_ANDROID && !UNITY_EDITOR
                    CacheDirectory = UnityEngine.Application.temporaryCachePath,
#endif
                    TickBudgetInMilliseconds = 2
                };
#if UNITY_EDITOR
                options.Flags |= PlatformFlags.LoadingInEditor;
#endif
                return PlatformInterface.Create(ref options) ?? throw new InvalidOperationException("EOS 创建平台失败。");
            }
            finally { Array.Clear(secret.Bytes, 0, secret.Bytes.Length); }
        }

#if !UNITY_ANDROID || UNITY_EDITOR
        // ConvertFrom-SecureString 在 Windows 上保存的是十六进制 DPAPI 密文，解密结果为 UTF-16LE。
        private static Utf8String DecryptSecret(string hex)
        {
            if ((hex.Length & 1) != 0) throw new InvalidDataException("EOS 密文格式无效。");
            var cipher = new byte[hex.Length / 2];
            for (int i = 0; i < cipher.Length; i++)
                if (!byte.TryParse(hex.Substring(i * 2, 2), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out cipher[i]))
                    throw new InvalidDataException("EOS 密文格式无效。");
            var pin = GCHandle.Alloc(cipher, GCHandleType.Pinned);
            var input = new Blob { Size = cipher.Length, Data = pin.AddrOfPinnedObject() };
            Blob output = default;
            byte[] unicode = null;
            try
            {
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output))
                    throw new InvalidDataException("当前 Windows 用户无法解密 EOS 测试密钥。");
                if (output.Size == 0 || (output.Size & 1) != 0) throw new InvalidDataException("EOS 密钥内容无效。");
                unicode = new byte[output.Size];
                Marshal.Copy(output.Data, unicode, 0, unicode.Length);
                var bytes = Encoding.Convert(Encoding.Unicode, Encoding.UTF8, unicode);
                try
                {
                    var terminated = new byte[bytes.Length + 1];
                    Buffer.BlockCopy(bytes, 0, terminated, 0, bytes.Length);
                    return new Utf8String(terminated);
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
            finally
            {
                if (unicode != null) Array.Clear(unicode, 0, unicode.Length);
                if (output.Data != IntPtr.Zero)
                {
                    for (int i = 0; i < output.Size; i++) Marshal.WriteByte(output.Data, i, 0);
                    LocalFree(output.Data);
                }
                pin.Free();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Blob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(ref Blob data, IntPtr description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, int flags, out Blob plaintext);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
#endif
    }
}
#endif
