#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Threading.Tasks;
using Steamworks;

namespace YC.Infrastructure.Multiplayer
{
    internal sealed class EosSteamTicket : IDisposable
    {
        internal const string Audience = "epiconlineservices";
        private const uint SpacewarAppId = 480;
        internal static ulong LoginAccount(uint appId, ulong account) =>
            appId == 0 || appId == SpacewarAppId ? 0 : account;
        private readonly TaskCompletionSource<string> ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Callback<GetTicketForWebApiResponse_t> callback;
        private HAuthTicket handle = HAuthTicket.Invalid;

        internal EosSteamTicket()
        {
            callback = Callback<GetTicketForWebApiResponse_t>.Create(OnTicket);
            try
            {
                handle = SteamUser.GetAuthTicketForWebApi(Audience);
                if (handle == HAuthTicket.Invalid) throw new InvalidOperationException("Steam 未能签发 EOS 登录票据。");
            }
            catch { Dispose(); throw; }
        }

        internal async Task<string> ReadAsync()
        {
            if (await Task.WhenAny(ready.Task, Task.Delay(30000)) != ready.Task)
                throw new TimeoutException("等待 Steam 登录票据超时。");
            return await ready.Task;
        }

        private void OnTicket(GetTicketForWebApiResponse_t info)
        {
            if (info.m_hAuthTicket != handle) return;
            if (info.m_eResult != EResult.k_EResultOK || info.m_cubTicket <= 0 ||
                info.m_rgubTicket == null || info.m_cubTicket > info.m_rgubTicket.Length)
                ready.TrySetException(new InvalidOperationException("Steam 登录票据无效（" + info.m_eResult + "）。"));
            else ready.TrySetResult(EncodeTicket(info.m_rgubTicket, info.m_cubTicket));
        }

        internal static string EncodeTicket(byte[] bytes, int length) =>
            BitConverter.ToString(bytes, 0, length).Replace("-", "");

        public void Dispose()
        {
            callback.Dispose();
            if (handle != HAuthTicket.Invalid && SteamBootstrap.IsInitialized) SteamUser.CancelAuthTicket(handle);
            handle = HAuthTicket.Invalid;
            ready.TrySetCanceled();
        }
    }
}
#endif
