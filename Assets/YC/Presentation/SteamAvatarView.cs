using UnityEngine;
using UnityEngine.UI;
using YC.Application.Sessions;
using YC.Infrastructure.Multiplayer;

namespace YC.Presentation
{
    public sealed class SteamAvatarView : MonoBehaviour
    {
        [SerializeField] private RawImage avatar;
        [SerializeField] private GameObject emptyAvatar;
        private ulong steamId;
        private Texture suppliedAvatar;
        private string thumbnailData;
        private Texture2D thumbnail;
        public bool IsConfigured => avatar != null;

        public void BindPlayer(int playerId, Texture fallback = null)
        {
            var launch = GameLaunchContext.Instance;
            BindSeat(launch != null && launch.Mode != LaunchMode.Local
                ? launch.Players.Find(player => player.PlayerId == playerId) : null, fallback);
        }
        public void BindSeat(PlayerSeat seat, Texture fallback = null)
        {
            if (seat?.OperatorId?.StartsWith("eos:", System.StringComparison.Ordinal) != true &&
                seat?.OperatorId?.StartsWith("steam:", System.StringComparison.Ordinal) != true)
            {
                Bind(seat?.SteamId ?? 0, fallback);
                return;
            }
            if (thumbnailData != seat.RoomAvatar)
            {
                ClearThumbnail();
                thumbnailData = seat.RoomAvatar;
                var pixels = RoomSteamProfile.DecodeAvatar(thumbnailData);
                if (pixels != null)
                {
                    thumbnail = new Texture2D(RoomSteamProfile.AvatarSize, RoomSteamProfile.AvatarSize, TextureFormat.RGBA32, false);
                    thumbnail.wrapMode = TextureWrapMode.Clamp;
                    thumbnail.LoadRawTextureData(pixels);
                    thumbnail.Apply(false, true);
                }
            }
            steamId = 0;
            suppliedAvatar = fallback;
            Refresh();
        }
        public void Bind(ulong id, Texture fallback = null)
        {
            ClearThumbnail();
            steamId = id;
            suppliedAvatar = fallback;
            Refresh();
        }
        private void OnDestroy() => ClearThumbnail();
        private void ClearThumbnail()
        {
            if (thumbnail != null)
            {
                if (avatar != null && avatar.texture == thumbnail) avatar.texture = null;
                if (UnityEngine.Application.isPlaying) Destroy(thumbnail);
                else DestroyImmediate(thumbnail);
            }
            thumbnail = null;
            thumbnailData = null;
        }
        private void OnEnable()
        {
#if !UNITY_ANDROID || UNITY_EDITOR
            SteamAvatarCache.Changed += OnAvatarChanged;
#endif
            Refresh();
        }
#if !UNITY_ANDROID || UNITY_EDITOR
        private void OnDisable() => SteamAvatarCache.Changed -= OnAvatarChanged;
#endif
        private void OnAvatarChanged(ulong id) { if (id == steamId) Refresh(); }
        private void Refresh()
        {
            if (avatar == null) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            var texture = thumbnail;
#else
            var texture = thumbnail != null ? thumbnail : SteamAvatarCache.Get(steamId);
#endif
            Texture displayed = texture != null ? texture : suppliedAvatar;
            avatar.texture = displayed;
            avatar.gameObject.SetActive(displayed != null);
            if (emptyAvatar != null) emptyAvatar.SetActive(displayed == null);
            if (displayed == null) return;
            var aspect = (float)displayed.width / Mathf.Max(1, displayed.height);
            avatar.uvRect = aspect > 1 ? new Rect((1 - 1 / aspect) / 2, 0, 1 / aspect, 1)
                : new Rect(0, (1 - aspect) / 2, 1, aspect);
        }
    }
}
