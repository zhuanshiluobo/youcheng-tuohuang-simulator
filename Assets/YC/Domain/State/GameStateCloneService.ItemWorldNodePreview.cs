using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Items;

namespace YC.Domain.State
{
    public sealed partial class EffectRuntimeState
    {
        internal EffectRuntimeState CreateItemWorldNodePreview(string nodeId)
        {
            var node=EffectNodes.Single(n=>n.EffectId==nodeId);
            var copy=(EffectRuntimeState)MemberwiseClone();
            copy.EffectNodes=new List<EffectNodeRuntimeState>(EffectNodes);
            copy.EffectNodes[EffectNodes.IndexOf(node)]=GameStateCloneService.DeepClone(node);
            return copy;
        }
    }
    public static partial class GameStateCloneService
    {
        [ThreadStatic] private static bool requireNativeItemWorldReferences,fullItemWorldNodePreviews,verifyItemWorldNodePreviews;
        [ThreadStatic] private static string rejectedItemWorldPreviewType;
        public static IDisposable UseFullItemWorldNodePreviewsForDiagnostics() => new ItemWorldNodePreviewScope(true,false);
        public static IDisposable VerifyItemWorldNodePreviewsForDiagnostics() => new ItemWorldNodePreviewScope(false,true);
        private sealed class ItemWorldNodePreviewScope : IDisposable
        {
            private readonly bool previousFull=fullItemWorldNodePreviews,previousVerify=verifyItemWorldNodePreviews;
            private bool closed;
            internal ItemWorldNodePreviewScope(bool full,bool verify) { fullItemWorldNodePreviews=previousFull||full;verifyItemWorldNodePreviews=previousVerify||verify; }
            public void Dispose() { if(closed)return;closed=true;fullItemWorldNodePreviews=previousFull;verifyItemWorldNodePreviews=previousVerify; }
        }
        [ThreadStatic] private static HashSet<Type> nativeItemWorldTypes;
        private static bool IsNativeItemWorldReference(Type type)
        {
            var known = nativeItemWorldTypes ??= new HashSet<Type>();
            if (known.Contains(type)) return true;
            bool accepted=type.IsValueType || type==typeof(string) || type.IsArray && type.GetArrayRank()==1 ||
                type.IsGenericType && type.GetGenericTypeDefinition()==typeof(List<>) ||
                !typeof(IList).IsAssignableFrom(type) && type.Assembly==typeof(GameState).Assembly && type.IsSerializable;
            if (accepted)
            {
                if (known.Count < 512) known.Add(type);
            }
            else rejectedItemWorldPreviewType=type.FullName;
            return accepted;
        }
        private static bool IsItemWorldPreviewField(string name) => name=="ItemZones" || name=="CharacterUses" || name=="CharacterCoverSlots" ||
            name=="FacilityCharacterBindings" || name=="Players" || name=="Map" || name=="Decks";

        // 借用字段必须是原生持久数据。用同一集合检查写集，可同时发现跨字段别名。
        // 若写集包含扩展类型，恢复原有的全图检查；严格检查期间不枚举扩展集合。
        private static bool HasItemWorldNodePreviewShape(GameState source)
        {
            using var timing = MeasureDiagnostic("transfer.node_preview.shape");
            var seen=reusableUniquenessReferences ?? new HashSet<object>(ReferenceEqualityComparer.Instance);
            reusableUniquenessReferences=null;
            bool previous=requireNativeItemWorldReferences;
            rejectedItemWorldPreviewType=null;
            try
            {
                requireNativeItemWorldReferences=true;
                seen.Add(source);
                var fields = StateCopyMetadata.For(typeof(GameState)).ReferenceFields;
                foreach(var field in fields)
                    if(!IsItemWorldPreviewField(field.Name) && !VisitPublicationShape(field.GetValue(source),seen)) return false;
                if (!useFullPublicationShapeTraversal && !IsSchedulingCopyVerificationEnabled)
                {
                    foreach (var field in fields)
                    {
                        if (!IsItemWorldPreviewField(field.Name) || VisitPublicationShape(field.GetValue(source), seen)) continue;
                        if (rejectedItemWorldPreviewType == null) return false;
                        break;
                    }
                    if (rejectedItemWorldPreviewType == null) return true;
                    rejectedItemWorldPreviewType = null;
                }
            }
            finally
            {
                requireNativeItemWorldReferences=previous;
                int count=seen.Count;seen.Clear();
                if(count<=MaximumRetainedUniquenessReferences && reusableUniquenessReferences==null)reusableUniquenessReferences=seen;
            }
            return HasUniqueMutableReferences(source);
        }
        internal static GameState CreateItemWorldNodePreview(GameState source,string nodeId,out GameState reference) =>
            CreateItemWorldNodePreviewForPublication(source,nodeId,out reference,out _);
        internal static GameState CreateItemWorldNodePreviewForPublication(GameState source,string nodeId,out GameState reference,out bool narrow)
        {
            rejectedItemWorldPreviewType=null;
            reference=verifyItemWorldNodePreviews?DeepClone(source):null;
            narrow=!fullItemWorldNodePreviews && ItemTransferService.NativeItemWorldNodePreviewsEnabled && HasItemWorldNodePreviewShape(source);
            if(!narrow)
            {
                using var fallback=MeasureDiagnostic("transfer.node_preview.fallback",rejectedItemWorldPreviewType??"alias_or_mode");
                return DeepClone(source);
            }
            using var sample=MeasureDiagnostic("transfer.node_preview");
            var preview=source.CreateItemTransferPreview();
            preview.EffectRuntime=source.EffectRuntime.CreateItemWorldNodePreview(nodeId);
            return preview;
        }
        internal static void VerifyItemWorldNodePreviewSource(GameState source,GameState reference)
        {
            if(reference!=null && !AreEquivalent(source,reference))throw new InvalidOperationException("节点物品预演改写了原始状态或借用历史。");
        }
        internal static void VerifyItemWorldNodePreviewResult(GameState actual,GameState reference,bool actualValid,bool expectedValid)
        {
            if(actualValid!=expectedValid || !AreEquivalent(actual,reference))throw new InvalidOperationException("节点物品预演与原完整克隆结果不一致。");
        }
    }
}
