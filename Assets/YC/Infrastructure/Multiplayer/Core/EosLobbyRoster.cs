using System.Collections.Generic;

namespace YC.Infrastructure.Multiplayer
{
    // EOS 的成员通知与大厅详情缓存可能在不同帧更新。
    internal sealed class EosLobbyRoster<T>
    {
        internal readonly HashSet<T> Members = new HashSet<T>();
        private readonly Dictionary<T, bool> notifications = new Dictionary<T, bool>();

        internal void MemberChanged(T member, bool joined)
        {
            notifications[member] = joined;
            if (joined) Members.Add(member);
            else Members.Remove(member);
        }

        internal bool TryMerge(HashSet<T> snapshot, T owner, T local)
        {
            foreach (var change in notifications)
            {
                if (change.Value) snapshot.Add(change.Key);
                else snapshot.Remove(change.Key);
            }
            if (!snapshot.Contains(owner) || !snapshot.Contains(local)) return false;
            Members.UnionWith(snapshot);
            return true;
        }
    }
}
