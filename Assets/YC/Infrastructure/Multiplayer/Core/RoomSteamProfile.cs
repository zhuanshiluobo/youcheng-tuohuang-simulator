using System;
using System.Text;
using YC.Application.Sessions;

namespace YC.Infrastructure.Multiplayer
{
    public static class RoomSteamProfile
    {
        public const int AvatarSize = 32;
        public const int AvatarBytes = AvatarSize * AvatarSize * 4;

        public static string DisplayName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var name = new StringBuilder();
            foreach (char c in value)
            {
                if (name.Length == 64) break;
                if (!char.IsControl(c)) name.Append(c == '<' ? '＜' : c == '>' ? '＞' : c);
            }
            if (name.Length > 0 && char.IsHighSurrogate(name[name.Length - 1])) name.Length--;
            return name.ToString().Trim();
        }

        public static byte[] DecodeAvatar(string encoded)
        {
            if (encoded == null || encoded.Length != (AvatarBytes + 2) / 3 * 4) return null;
            try
            {
                var pixels = Convert.FromBase64String(encoded);
                return pixels.Length == AvatarBytes ? pixels : null;
            }
            catch (FormatException) { return null; }
        }

        public static bool TryApply(PlayerSeat seat, string name, string avatar, bool receivedBefore)
        {
            if (seat == null || name == null || name.Length > 64) return false;
            name = DisplayName(name);
            if (name.Length == 0 || (avatar != null && DecodeAvatar(avatar) == null)) return false;
            if (receivedBefore && (seat.PlayerName != name || seat.RoomAvatar != null || avatar == null)) return false;
            seat.PlayerName = name;
            seat.RoomAvatar = avatar;
            return true;
        }
    }
}
