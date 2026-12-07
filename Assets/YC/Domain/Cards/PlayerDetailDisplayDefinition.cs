using System;
using System.Collections.Generic;

namespace YC.Domain.Cards
{
    public enum PlayerDetailDisplayCategory { PlayerEffect, StorageArea, QuickAction, Immediate, Public }
    public enum PlayerDetailActivation { Subscription, Delayed, Held }

    /// <summary>通用数据驱动的详细条目整数参数修正声明；按已选可见规则事实动态汇总，不写死单卡逻辑。</summary>
    [Serializable]
    public sealed class PlayerDetailParameterAdjustment
    {
        public string RuleRef = string.Empty;
        public string Parameter = string.Empty;
        public int Delta;
        public int? OverrideValue;
    }

    /// <summary>通用数据驱动的详细条目模板切换规则；满足规则与数值条件时选用指定文案模板与参数集。</summary>
    [Serializable]
    public sealed class PlayerDetailRuleVariant
    {
        public List<string> AllRuleRefs = new List<string>();
        public List<string> AnyRuleRefs = new List<string>();
        public List<string> ExcludedRuleRefs = new List<string>();
        public Dictionary<string, int> MinIntegers = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> MaxIntegers = new Dictionary<string, int>(StringComparer.Ordinal);
        public string TemplateKey = string.Empty;
        public List<string> ParameterNames = new List<string>();
        public string DisplayName = string.Empty;
    }

    /// <summary>通用数据驱动的详细条目同段追加子句；当关联规则激活时无新增时机图标地并入主条目正文。</summary>
    [Serializable]
    public sealed class PlayerDetailRuleAppend
    {
        public string RuleRef = string.Empty;
        public YC.Domain.Presentation.GameplayTextRef TextRef;
    }

    /// <summary>通用数据驱动的详细条目汇总配置；将多张关联回合/规则卡对同一主效果的改动汇总到单一条目展示。</summary>
    [Serializable]
    public sealed class PlayerDetailRuleAggregation
    {
        // "owner" 只匹配 RuleOwnerItemId == SourceItemId；"entrepreneur" 匹配同玩家当前企业家下的全部已选规则事实。
        public string RuleScope = "owner";
        public string BaseTemplateKey = string.Empty;
        public List<string> BaseParameterNames = new List<string>();
        public Dictionary<string, int> BaseIntegers = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<PlayerDetailParameterAdjustment> Adjustments = new List<PlayerDetailParameterAdjustment>();
        public List<PlayerDetailRuleVariant> TemplateVariants = new List<PlayerDetailRuleVariant>();
        public List<PlayerDetailRuleAppend> AppendedClauses = new List<PlayerDetailRuleAppend>();
    }

    /// <summary>内容包提供的玩家文案及展示分类；不是可写规则状态。</summary>
    [Serializable]
    public sealed class PlayerDetailDisplayDefinition
    {
        public string DefinitionId = string.Empty, AbilityId = string.Empty, DetailSlot = string.Empty;
        public string DisplayName = string.Empty, EffectText = string.Empty;
        // 只读展示条件；不授予来源、动作或规则。空RuleRef保留旧内容行为。
        public string RequiredRuleRef = string.Empty, RequiredRuleBinding = "owner";
        public YC.Domain.Presentation.GameplayTextRef EffectTextRef;
        public PlayerDetailDisplayCategory DisplayCategory;
        public PlayerDetailActivation Activation;
        public List<string> StorageLocalZoneIds = new List<string>();
        public bool IncludeCoverSlots;
        // 可选供应区标记显隐覆盖：null 沿用旧默认行为；false 禁止在该条目重复渲染能力牌供应区标记。
        public bool? IncludeSupplyMarkers;
        public PlayerDetailRuleAggregation RuleAggregation;
    }
}
