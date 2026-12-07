using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using YC.Infrastructure.Multiplayer;

namespace YC.Presentation
{
    /// <summary>联机续局房间中房主为缺席席位分配替补成员的窗口逻辑。</summary>
    internal sealed class ResumeSeatAssignmentPresenter
    {
        private readonly GenericWindowView window;
        private readonly Text message;
        private readonly Button nextMemberButton;
        private readonly IReadOnlyList<Button> rows;
        private readonly IReadOnlyList<Text> rowTexts;
        private readonly IReadOnlyList<Text> rowTimes;
        private readonly IReadOnlyList<Button> deleteButtons;
        private readonly Action<int> clearRowDetails;

        private readonly string seatsTitle;
        private readonly string seatsHint;
        private readonly string seatFormat;
        private readonly string presentLabel;
        private readonly string absentLabel;
        private readonly string memberFormat;
        private readonly string noMemberLabel;
        private readonly string selectedFormat;
        private readonly string errorFormat;

        private RoomState room;
        private int selected = -1;
        private int memberIndex;
        private bool busy;
        private float nextRoomRefresh;
        private string seatError;
        private readonly string[] labels;

        public ResumeSeatAssignmentPresenter(
            GenericWindowView window,
            Text message,
            Button nextMemberButton,
            IReadOnlyList<Button> rows,
            IReadOnlyList<Text> rowTexts,
            IReadOnlyList<Text> rowTimes,
            IReadOnlyList<Button> deleteButtons,
            Action<int> clearRowDetails,
            string seatsTitle,
            string seatsHint,
            string seatFormat,
            string presentLabel,
            string absentLabel,
            string memberFormat,
            string noMemberLabel,
            string selectedFormat,
            string errorFormat)
        {
            this.window = window;
            this.message = message;
            this.nextMemberButton = nextMemberButton;
            this.rows = rows;
            this.rowTexts = rowTexts;
            this.rowTimes = rowTimes;
            this.deleteButtons = deleteButtons;
            this.clearRowDetails = clearRowDetails;
            this.seatsTitle = seatsTitle;
            this.seatsHint = seatsHint;
            this.seatFormat = seatFormat;
            this.presentLabel = presentLabel;
            this.absentLabel = absentLabel;
            this.memberFormat = memberFormat;
            this.noMemberLabel = noMemberLabel;
            this.selectedFormat = selectedFormat;
            this.errorFormat = errorFormat;
            labels = new string[rows.Count];
        }

        public bool CanStart()
        {
            var current = OnlineRoomServiceProvider.GetActive()?.GetCurrentRoom();
            return current?.Resume != null && !current.HasStarted && current.LocalPlayerId == current.HostPlayerId;
        }

        public bool Refresh()
        {
            room = OnlineRoomServiceProvider.GetActive()?.GetCurrentRoom();
            if (room?.Resume == null || room.HasStarted)
            {
                window.Hide();
                return false;
            }

            var hint = room.WaitingMembers.Count == 0
                ? noMemberLabel
                : string.Format(memberFormat, room.WaitingMembers[memberIndex % room.WaitingMembers.Count].PlayerName, seatsHint);
            window.SetContent(seatsTitle, string.Empty, seatError == null ? hint : string.Format(errorFormat, seatError));
            nextMemberButton.gameObject.SetActive(true);
            nextMemberButton.interactable = !busy && room.WaitingMembers.Count > 1;

            for (int i = 0; i < rows.Count; i++)
            {
                clearRowDetails?.Invoke(i);
                rowTimes[i].gameObject.SetActive(false);
                deleteButtons[i].gameObject.SetActive(false);
                rows[i].gameObject.SetActive(i < room.Seats.Count);
                if (i >= room.Seats.Count) continue;
                var seat = room.Seats[i];
                var original = room.Resume.Seats.Find(s => s.PlayerId == seat.PlayerId);
                labels[i] = string.Format(seatFormat, seat.PlayerId, original?.PlayerName, seat.PlayerName,
                    seat.LobbyMemberPresent ? presentLabel : absentLabel);
            }
            UpdateSelection();
            return true;
        }

        public void Tick()
        {
            if (busy || Time.unscaledTime < nextRoomRefresh) return;
            nextRoomRefresh = Time.unscaledTime + 0.5f;
            Refresh();
        }

        public void Select(int index)
        {
            if (busy || index < 0 || index >= rows.Count) return;
            selected = index;
            seatError = null;
            Refresh();
        }

        public void NextMember()
        {
            if (busy) return;
            seatError = null;
            memberIndex++;
            Refresh();
        }

        public void SetBusy(bool value)
        {
            busy = value;
            nextMemberButton.interactable = !value && room != null && room.WaitingMembers.Count > 1;
            UpdateSelection();
        }

        public void UpdateSelection()
        {
            for (int i = 0; i < rows.Count; i++)
            {
                rowTexts[i].text = i == selected ? string.Format(selectedFormat, labels[i]) : labels[i];
                rows[i].interactable = !busy;
                deleteButtons[i].interactable = false;
            }
            bool canConfirm = selected >= 0 && room != null && selected < room.Seats.Count &&
                room.LocalPlayerId == room.HostPlayerId &&
                room.Seats[selected].PlayerId != room.HostPlayerId &&
                !room.Seats[selected].LobbyMemberPresent &&
                room.WaitingMembers.Count > 0;
            window.ConfirmButton.interactable = !busy && canConfirm;
        }

        public void Confirm()
        {
            if (busy || selected < 0 || room == null || room.WaitingMembers.Count == 0) return;
            seatError = null;
            try
            {
                var service = OnlineRoomServiceProvider.GetActive() as IResumableOnlineRoomService;
                var member = room.WaitingMembers[memberIndex % room.WaitingMembers.Count];
                service.AssignResumeSeat(member.MemberId, room.Seats[selected].PlayerId);
                selected = -1;
                Refresh();
            }
            catch (Exception ex)
            {
                seatError = ex.Message;
                message.text = string.Format(errorFormat, seatError);
            }
        }
    }
}
