#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
using System;
using System.Threading.Tasks;
using Epic.OnlineServices;
using Epic.OnlineServices.Connect;
using Epic.OnlineServices.Platform;
using UnityEngine;
#if UNITY_EDITOR_WIN
using System.IO;
using System.Runtime.InteropServices;
using UnityEditor.PackageManager;
#endif

namespace YC.Infrastructure.Multiplayer
{
    // Unity 主线程拥有 SDK；调用方在 Update 中 Tick，在最终退出时 Dispose。
    internal sealed class EosGuestSession : IDisposable
    {
        public PlatformInterface Platform { get; private set; }
        public ProductUserId LocalUserId { get; private set; }
        private Task<ProductUserId> login;
        // 每次认证使用独立的局部完成源，防止预热登录与过期续期并发时互相覆盖；这里只登记以便释放时统一取消。
        private readonly System.Collections.Generic.HashSet<TaskCompletionSource<ProductUserId>> pendingResults =
            new System.Collections.Generic.HashSet<TaskCompletionSource<ProductUserId>>();
        private ulong authenticatedSteamId;
        internal ulong ProfileSteamId { get; private set; }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private EosSteamTicket steamTicket;
#endif
        private const int LoginTimeoutMs = 14_000;
        private const int MaxLoginAttempts = 3;
        private static readonly int[] LoginRetryDelaysMs = { 500, 1200 };
        private ulong expirationNotification;
        private bool initialized;
#if UNITY_EDITOR_WIN
        private IntPtr library;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr handle, string name);
        [DllImport("kernel32.dll")]
        private static extern bool FreeLibrary(IntPtr handle);
#endif

        public EosGuestSession()
        {
            var config = EosTestConfiguration.Load();
            try
            {
#if UNITY_EDITOR_WIN
                const string package = "Packages/com.nomadcity.eos-sdk-windows";
                var info = PackageInfo.FindForAssetPath(package + "/package.json");
                library = LoadLibraryW(Path.Combine(info.resolvedPath, "Runtime/Windows/x64/EOSSDK-Win64-Shipping.dll"));
                if (library == IntPtr.Zero) throw new DllNotFoundException("无法载入 EOS Windows x64 运行库。");
                Bindings.Hook(library, GetProcAddress);
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var bootstrap = new AndroidJavaClass("com.zhuanshiluobo.nomadcity.EosAndroidBootstrap"))
                    bootstrap.CallStatic("initialize", activity);
                var options = new AndroidInitializeOptions { ProductName = config.ProductName, ProductVersion = UnityEngine.Application.version,
                    SystemInitializeOptions = new AndroidInitializeOptionsSystemInitializeOptions() };
#else
                var options = new InitializeOptions { ProductName = config.ProductName, ProductVersion = UnityEngine.Application.version };
#endif
                Require(PlatformInterface.Initialize(ref options), "初始化 SDK");
                initialized = true;
                Platform = config.CreatePlatform();
                var expiration = new AddNotifyAuthExpirationOptions();
                expirationNotification = Platform.GetConnectInterface().AddNotifyAuthExpiration(ref expiration, null, OnAuthExpiration);
            }
            catch { Dispose(); throw; }
        }

        public void Warmup()
        {
            if (Platform == null) return;
            if (login != null && !login.IsCompleted) return;
            if (LocalUserId != null && Platform.GetConnectInterface().GetLoginStatus(LocalUserId) == LoginStatus.LoggedIn) return;
            ObserveWarmup(LoginAsync());
        }

        private async void ObserveWarmup(Task<ProductUserId> task)
        {
            try { await task; }
            catch (Exception ex) { if (Platform != null) Debug.LogWarning("[EOS] 预热登录未完成（进房时将重试）：" + ex.Message); }
        }

        public Task<ProductUserId> LoginAsync()
        {
            if (Platform == null) throw new ObjectDisposedException(nameof(EosGuestSession));
            if (login != null && !login.IsCompleted) return login;
            ulong account = 0;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            ProfileSteamId = SteamBootstrap.Instance != null && SteamBootstrap.Instance.InitializeForEos()
                ? Steamworks.SteamUser.GetSteamID().m_SteamID : 0;
            if (ProfileSteamId != 0) account = EosSteamTicket.LoginAccount(Steamworks.SteamUtils.GetAppID().m_AppId, ProfileSteamId);
#endif
            if (LocalUserId != null && account == authenticatedSteamId &&
                Platform.GetConnectInterface().GetLoginStatus(LocalUserId) == LoginStatus.LoggedIn)
                return Task.FromResult(LocalUserId);
            LocalUserId = null;
            return login = AuthenticateAsync(account, null);
        }

        internal static bool IsTransientLoginError(Result code) =>
            code == Result.TimedOut || code == Result.NoConnection || code == Result.TooManyRequests ||
            code == Result.ServiceFailure || code == Result.UnexpectedError || code == Result.OperationWillRetry;

        private async Task<ProductUserId> AuthenticateAsync(ulong account, ProductUserId renewing)
        {
            Exception lastError = null;
            for (int attempt = 1; attempt <= MaxLoginAttempts; attempt++)
            {
                if (Platform == null) throw new OperationCanceledException();
                try
                {
                    return await AuthenticateOnceAsync(account, renewing);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (attempt < MaxLoginAttempts && ShouldRetryLogin(ex))
                {
                    lastError = ex;
                    int delay = LoginRetryDelaysMs[Math.Min(attempt - 1, LoginRetryDelaysMs.Length - 1)];
                    Debug.LogWarning($"[EOS] 首次登录第 {attempt} 次未完成，{delay}ms 后自动重试：{ex.Message}");
                    await Task.Delay(delay);
                }
            }
            throw lastError ?? new InvalidOperationException("EOS 登录失败。");
        }

        private static bool ShouldRetryLogin(Exception ex)
        {
            if (ex is TimeoutException) return true;
            if (ex is EosResultException eos) return IsTransientLoginError(eos.Code);
            return false;
        }

        private sealed class EosResultException : InvalidOperationException
        {
            internal readonly Result Code;
            internal EosResultException(Result code, string message) : base(message) { Code = code; }
        }

        private async Task<ProductUserId> AuthenticateOnceAsync(ulong account, ProductUserId renewing)
        {
            var result = new TaskCompletionSource<ProductUserId>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingResults.Add(result);
            try
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (account != 0)
                {
                    if (!SameSteamUser(account)) throw new InvalidOperationException("Steam 账号已退出或更换，请重新进入房间。");
                    steamTicket = new EosSteamTicket();
                    string token = await steamTicket.ReadAsync();
                    if (Platform == null) throw new OperationCanceledException();
                    if (!SameSteamUser(account)) throw new InvalidOperationException("Steam 账号已更换，请重新进入房间。");
                    var options = new LoginOptions { Credentials = new Credentials { Type = ExternalCredentialType.SteamSessionTicket, Token = token } };
                    Platform.GetConnectInterface().Login(ref options, null, OnLogin);
                }
                else
#endif
                if (renewing != null) LoginWithDevice(OnLogin);
                else
                {
                    var device = new CreateDeviceIdOptions { DeviceModel = SystemInfo.deviceModel };
                    Platform.GetConnectInterface().CreateDeviceId(ref device, null, (ref CreateDeviceIdCallbackInfo info) =>
                    {
                        if (Platform == null) return;
                        if (info.ResultCode == Result.Success || info.ResultCode == Result.DuplicateNotAllowed) LoginWithDevice(OnLogin);
                        else result.TrySetException(Error(info.ResultCode, "准备游客设备身份"));
                    });
                }
                if (await Task.WhenAny(result.Task, Task.Delay(LoginTimeoutMs)) != result.Task)
                    throw new TimeoutException("EOS 登录超时，请检查网络连接后重试。");
                var user = await result.Task;
                if (Platform == null) throw new OperationCanceledException();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (account != 0 && !SameSteamUser(account)) throw new InvalidOperationException("Steam 账号已更换，请重新进入房间。");
#endif
                if (user == null || !user.IsValid() || Platform.GetConnectInterface().GetLoginStatus(user) != LoginStatus.LoggedIn ||
                    (renewing != null && user != renewing))
                    throw new InvalidOperationException("EOS 未返回当前玩家的有效身份。");
                LocalUserId = user;
                authenticatedSteamId = account;
                Debug.Log(account != 0 ? "[EOS] Steam 账号已通过 EOS 验证。" : "[EOS] 已登录设备游客。");
                return user;
            }
            finally
            {
                pendingResults.Remove(result);
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                steamTicket?.Dispose();
                steamTicket = null;
#endif
            }

            void OnLogin(ref LoginCallbackInfo info)
            {
                if (Platform == null) return;
                if (renewing == null && info.ResultCode == Result.InvalidUser && info.ContinuanceToken != null)
                {
                    var create = new CreateUserOptions { ContinuanceToken = info.ContinuanceToken };
                    Platform.GetConnectInterface().CreateUser(ref create, null, (ref CreateUserCallbackInfo created) => Finish(created.ResultCode, created.LocalUserId));
                }
                else Finish(info.ResultCode, info.LocalUserId);
            }
            void Finish(Result code, ProductUserId user)
            {
                if (Platform == null) return;
                if (code == Result.Success) result.TrySetResult(user);
                else result.TrySetException(Error(code, account != 0 ? "Steam 账号登录" : "游客登录"));
            }
        }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private static bool SameSteamUser(ulong id) => SteamBootstrap.IsInitialized &&
            Steamworks.SteamUser.BLoggedOn() && Steamworks.SteamUser.GetSteamID().m_SteamID == id;
#endif

        private void LoginWithDevice(OnLoginCallback complete)
        {
            var options = new LoginOptions
            {
                Credentials = new Credentials { Type = ExternalCredentialType.DeviceidAccessToken },
                UserLoginInfo = new UserLoginInfo { DisplayName = "游客" }
            };
            Platform.GetConnectInterface().Login(ref options, null, complete);
        }

        private void OnAuthExpiration(ref AuthExpirationCallbackInfo info)
        {
            if (Platform == null || LocalUserId == null || info.LocalUserId != LocalUserId) return;
            if (login != null && !login.IsCompleted) return;
            login = AuthenticateAsync(authenticatedSteamId, LocalUserId);
            ObserveRenewal(login);
        }

        private async void ObserveRenewal(Task<ProductUserId> renewal)
        {
            try { await renewal; }
            catch (Exception ex) { if (Platform != null) Debug.LogWarning("[EOS] 登录续期失败：" + ex.Message); }
        }

        internal static void Require(Result result, string action)
        {
            if (result != Result.Success) throw Error(result, action);
        }

        private static Exception Error(Result result, string action) => new EosResultException(result, $"EOS {action}失败（{result}）。");

        public void Dispose()
        {
            var platform = Platform;
            Platform = null;
            foreach (var pending in new System.Collections.Generic.List<TaskCompletionSource<ProductUserId>>(pendingResults))
                pending.TrySetCanceled();
            pendingResults.Clear();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            steamTicket?.Dispose();
            steamTicket = null;
#endif
            LocalUserId = null;
            if (platform != null && expirationNotification != 0)
                platform.GetConnectInterface().RemoveNotifyAuthExpiration(expirationNotification);
            platform?.Release();
            if (initialized)
            {
                initialized = false;
                PlatformInterface.Shutdown();
            }
#if UNITY_EDITOR_WIN
            if (library != IntPtr.Zero)
            {
                Bindings.Unhook();
                FreeLibrary(library);
                library = IntPtr.Zero;
            }
#endif
        }
    }
}
#endif
