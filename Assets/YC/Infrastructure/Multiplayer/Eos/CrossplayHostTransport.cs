#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using Mirror;

namespace YC.Infrastructure.Multiplayer
{
    internal sealed class CrossplayHostTransport : MultiplexTransport
    {
        public override int GetBatchThreshold(int channelId) =>
            System.Math.Min(transports[0].GetBatchThreshold(channelId), transports[1].GetBatchThreshold(channelId));

        public override void Shutdown()
        {
            base.Shutdown();
            foreach (var child in transports)
            {
                child.CancelInvoke();
#pragma warning disable CS0618
                child.OnServerConnected = null;
#pragma warning restore CS0618
                child.OnServerConnectedWithAddress = null;
                child.OnServerDataReceived = null;
                child.OnServerError = null;
                child.OnServerTransportException = null;
                child.OnServerDisconnected = null;
            }
        }
        public override void OnApplicationQuit() { }
    }
}
#else
namespace YC.Infrastructure.Multiplayer { internal sealed class CrossplayHostTransport : UnityEngine.MonoBehaviour { } }
#endif
