using System;
using YC.Domain.Effects;
using YC.Domain.Interactions;
using YC.Domain.Presentation;

namespace YC.Presentation.Workflows
{
    /// <summary>
    /// 即时主要行动入口渲染器：不弹出任何选择式弹窗，仅清理残留地图高亮并更新底部提示，
    /// 由主页右侧行动按钮提交所选主要行动、由右下角“结束行动”提交放弃。
    /// </summary>
    public sealed class MainActionEntryInteractionUiCoordinator : IInteractionRequestRenderer
    {
        public const string DefaultPrompt = "请点击右侧行动按钮选择要执行的主要行动，或点击结束行动放弃。";

        private readonly Func<int> getLocalPlayerId;
        private readonly Action clearHighlights;
        private readonly Action<string> setPrompt;
        private readonly Func<GameplayTextRef, string> resolveText;
        private string renderedInteractionId = string.Empty;
        private int renderedRevision = -1;

        public MainActionEntryInteractionUiCoordinator(
            Func<int> getLocalPlayerId,
            Action clearHighlights,
            Action<string> setPrompt,
            Func<GameplayTextRef, string> resolveText = null)
        {
            this.getLocalPlayerId = getLocalPlayerId ?? throw new ArgumentNullException(nameof(getLocalPlayerId));
            this.clearHighlights = clearHighlights;
            this.setPrompt = setPrompt;
            this.resolveText = resolveText;
        }

        public string Id => "main-action-entry.interaction";

        public int Priority => 320;

        public bool CanRender(InteractionRequestProjection request) =>
            request != null &&
            request.VisibleToViewer &&
            request.Status == "open" &&
            request.AnsweringPlayerId == getLocalPlayerId() &&
            request.InteractionTypeId == LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction;

        public void Render(InteractionRequestProjection request)
        {
            if (!CanRender(request))
            {
                Clear();
                return;
            }

            if (renderedInteractionId == request.InteractionId && renderedRevision == request.StateRevision)
            {
                return;
            }

            renderedInteractionId = request.InteractionId ?? string.Empty;
            renderedRevision = request.StateRevision;
            clearHighlights?.Invoke();

            string prompt = null;
            if (request.Presentation?.Prompt != null && resolveText != null)
            {
                prompt = resolveText(request.Presentation.Prompt);
            }
            setPrompt?.Invoke(string.IsNullOrWhiteSpace(prompt) ? DefaultPrompt : prompt);
        }

        public void Clear()
        {
            renderedInteractionId = string.Empty;
            renderedRevision = -1;
        }
    }
}
