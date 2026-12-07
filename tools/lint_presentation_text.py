#!/usr/bin/env python3
"""
NoMadCity 全仓文案、转译规则、术语表与 Lua 硬编码静态 Linter。

严格遵守 AGENTS.md 第 7 节红线：绝不访问或遍历 `游城拓荒/UI素材`。
用法:
    python -X utf8 tools/lint_presentation_text.py
"""
import json
import os
import re
import sys

REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
FORBIDDEN_DIR_FRAGMENT = os.path.normpath(os.path.join("游城拓荒", "UI素材"))

KEY_PATTERN = re.compile(r"^[a-z][a-z0-9_.-]*:[a-zA-Z0-9_.-]+$")
PACK_ID_PATTERN = re.compile(r"^[a-z][a-z0-9]*(?:[._-][a-z0-9]+)*$")
ICON_TAG_PATTERN = re.compile(r"\[icon:([^\]|]+)(?:\|([^\]]+))?\]")
UNICODE_CJK_ESCAPE_PATTERN = re.compile(r"\\u(?:4[eE][0-9a-fA-F]{2}|[5-9][0-9a-fA-F]{3})")

# 禁用术语（对照 docs/规则/项目术语表.md）
FORBIDDEN_TERMS_ALL = [
    ("源石碎片", "应统一使用“源石”"),
    ("建筑面板", "应统一使用“城市面板”"),
    ("建筑花费", "应统一使用“建设费用”"),
    ("建设卡", "应统一使用“设施卡”"),
    ("建设牌堆", "应统一使用“设施卡牌堆”"),
    ("持有奖励区", "应统一使用“玩家奖励区”"),
    ("牌载Cube", "应统一使用“牌载标记”"),
    ("建造了建筑", "应统一使用“建设了设施卡”"),
]
FORBIDDEN_TERMS_PRESENTATION = FORBIDDEN_TERMS_ALL + [
    ("设施牌", "应统一使用“设施卡”（牌堆写作“设施卡牌堆”）"),
]

# 转译结构违规正则（对照 docs/设计/转译文本编写规则.md）
TRANSLITERATION_RULES = [
    (re.compile(r"\[b\]\s*立即[①②③④⑤]"), "禁止使用旧式 `[b]立即①[/b]`，应改用 `[icon:core:timing.immediate][icon:core:rule.limited_marker]`"),
    (re.compile(r"\[b\][^\[]*\[icon:[^\]]+\][^\[]*\[/b\]"), "禁止用 `[b]...[/b]` 包裹 `[icon:...]` 图标"),
    (re.compile(r"\[b\]\s*[+-]?\d+\s*\[/b\]"), "禁止用 `[b]...[/b]` 包裹纯数字"),
    (re.compile(r"\]\s*，再\s*\[icon:"), "相邻图标间禁止保留 `，再`"),
    (re.compile(r"\[icon:[^\]]+\]\s*[、,]\s*\[icon:"), "连续同类/顺序操作图标间禁止夹杂顿号或半角逗号（多选请用 `/`）"),
    (re.compile(r"\[icon:core:syntax\.condition\][^\u3002；;\n]*\[icon:core:syntax\.condition\]"), "同一条款内禁止连续误用双条件符 `[icon:core:syntax.condition]`"),
    (re.compile(r"[\u2212\u25B6]"), "禁止使用方正/汉仪缺字字符 `−`(U+2212) 或 `▶`(U+25B6)"),
    (re.compile(r"\[icon:core:timing\.immediate\]："), "时序图标 `[icon:core:timing.immediate]` 后禁止加冒号 `：`"),
    (re.compile(r"移除自己(?:的)?\d+个影响力|移除\d+个(?:自己|你)的影响力"), "无额外限定的移除自己影响力应使用 `[icon:core:rule.remove_own_influence]`"),
    (re.compile(r"移除(?:此牌|本牌|卡牌)上(?:的)?\d+个标记"), "无特殊限定的移除卡牌标记应使用 `[icon:core:rule.remove_card_marker]`"),
]

# 仅允许极少数确实需要分段换行的多行列表键白名单
MULTILINE_KEY_ALLOWLIST = set()

# Core Lua 中极少数历史日志/非面向玩家内部诊断白名单（保持为空以追求零硬编码）
LUA_CHINESE_ALLOWLIST_FILES = set()


def is_forbidden_path(path: str) -> bool:
    return FORBIDDEN_DIR_FRAGMENT in os.path.normpath(path)


def decode_unicode_escapes(text: str) -> str:
    def _repl(m):
        return chr(int(m.group(1), 16))
    return re.sub(r"\\u([0-9a-fA-F]{4})", _repl, text)


def strip_lua_comments(source: str) -> str:
    # Remove block comments --[[ ... ]] and --[=[ ... ]=]
    out = re.sub(r"--\[(=*)\[.*?\]\1\]", "", source, flags=re.S)
    # Remove single-line comments -- ...
    lines = []
    for line in out.splitlines():
        in_sq = False
        in_dq = False
        escaped = False
        cut = len(line)
        for idx, ch in enumerate(line):
            if escaped:
                escaped = False
                continue
            if ch == "\\":
                escaped = True
                continue
            if ch == "'" and not in_dq:
                in_sq = not in_sq
            elif ch == '"' and not in_sq:
                in_dq = not in_dq
            elif not in_sq and not in_dq and ch == "-" and idx + 1 < len(line) and line[idx + 1] == "-":
                cut = idx
                break
        lines.append(line[:cut])
    return "\n".join(lines)


def load_core_icons(errors):
    icons_path = os.path.join(REPO_ROOT, "Assets", "StreamingAssets", "Content", "core", "presentation", "icons.json")
    data = json.load(open(icons_path, encoding="utf-8"))
    if data.get("schemaVersion") != 1:
        errors.append(f"[SCHEMA] {os.path.relpath(icons_path, REPO_ROOT)}: icons.json 应保持 schemaVersion=1，实际为 {data.get('schemaVersion')}")
    icon_map = {}
    for item in data.get("icons", []):
        icon_map[item["id"]] = item
    return icon_map


def lint_presentation_files(icon_map, errors):
    core_dir = os.path.join(REPO_ROOT, "Assets", "StreamingAssets", "Content", "core")
    pack_path = os.path.join(core_dir, "pack.json")
    pack = json.load(open(pack_path, encoding="utf-8"))
    if not PACK_ID_PATTERN.match(pack.get("packId", "")):
        errors.append(f"[PACKID] core/pack.json packId 非法: {pack.get('packId')}")

    pres = pack.get("presentation", {})
    if pres.get("schemaVersion") != 1:
        errors.append(f"[SCHEMA] core/pack.json presentation.schemaVersion 应为 1，实际为 {pres.get('schemaVersion')}")

    defaults_path = os.path.join(core_dir, pres.get("defaults", "presentation/defaults.json"))
    defaults_data = json.load(open(defaults_path, encoding="utf-8"))
    if defaults_data.get("schemaVersion") != 1:
        errors.append(f"[SCHEMA] {os.path.relpath(defaults_path, REPO_ROOT)}: defaults.json 应保持 schemaVersion=1")

    text_files = [os.path.join(core_dir, rel) for rel in pres.get("texts", [])]
    # Include built-in dev DIY packs' presentation text files
    dev_diy = os.path.join(REPO_ROOT, "内置DIY", "开发中")
    if os.path.isdir(dev_diy):
        for dp, dns, fns in os.walk(dev_diy):
            if is_forbidden_path(dp):
                dns[:] = []
                continue
            for fn in sorted(fns):
                if fn == "pack.json":
                    p = os.path.join(dp, fn)
                    dpk = json.load(open(p, encoding="utf-8"))
                    pid = dpk.get("packId", "")
                    if pid and not PACK_ID_PATTERN.match(pid):
                        errors.append(f"[PACKID] {os.path.relpath(p, REPO_ROOT)} packId 非法: {pid}")
                    for rel in (dpk.get("presentation") or {}).get("texts", []):
                        full = os.path.join(dp, rel)
                        if os.path.isfile(full):
                            text_files.append(full)

    all_templates = {}
    for tf in text_files:
        rel = os.path.relpath(tf, REPO_ROOT).replace("\\", "/")
        raw_str = open(tf, encoding="utf-8").read()
        data = json.load(open(tf, encoding="utf-8"))
        if data.get("schemaVersion") != 2:
            errors.append(f"[SCHEMA] {rel}: 正式 texts 文件必须为 schemaVersion=2，实际为 {data.get('schemaVersion')}")
        # Check raw unicode escapes
        if UNICODE_CJK_ESCAPE_PATTERN.search(raw_str):
            errors.append(f"[ESCAPE] {rel}: 禁止在文案 JSON 中使用 \\uXXXX 编码中文")

        texts_obj = data.get("messages", {})
        for key, entry in texts_obj.items():
            if not KEY_PATTERN.match(key):
                errors.append(f"[KEY] {rel}::{key}: 键名不符合 KeyPattern")
            tmpl = entry.get("template", "") if isinstance(entry, dict) else str(entry)
            all_templates[key] = (rel, tmpl)

            # Forbidden terms
            for term, advice in FORBIDDEN_TERMS_PRESENTATION:
                if term in tmpl:
                    errors.append(f"[TERM] {rel}::{key}: 含禁用术语 `{term}` ({advice})")

            # Hard newline inside single-paragraph template (allow inter-paragraph after 。！？；} or structured list after ：/） -> ·/[b])
            if "\n" in tmpl and key not in MULTILINE_KEY_ALLOWLIST:
                for nm in re.finditer(r"(.)\n(.)", tmpl):
                    prev_ch, next_ch = nm.group(1), nm.group(2)
                    valid_break = (prev_ch in "。！？；}") or (prev_ch in "：）" and next_ch in "·[")
                    if not valid_break:
                        errors.append(f"[NEWLINE] {rel}::{key}: 段内禁止人工硬换行 `{prev_ch}\\n{next_ch}`")

            # Transliteration regex rules (skip icon-enforcement on pure .alt/.value_alt keys)
            is_alt_key = key.endswith(".alt") or key.endswith(".value_alt")
            for pat, msg in TRANSLITERATION_RULES:
                if is_alt_key and "应使用 `[icon:" in msg:
                    continue
                if pat.search(tmpl):
                    errors.append(f"[RULE] {rel}::{key}: {msg} -> `{tmpl[:80]}`")

            # Icon existence & valueRequired check (for core:* icons)
            for im in ICON_TAG_PATTERN.finditer(tmpl):
                icon_id = im.group(1)
                args_str = im.group(2) or ""
                if icon_id.startswith("core:"):
                    if icon_id not in icon_map:
                        errors.append(f"[ICON] {rel}::{key}: 引用了未注册的 core 图标 `{icon_id}`")
                    else:
                        idef = icon_map[icon_id]
                        if idef.get("valueRequired") and "value=" not in args_str:
                            errors.append(f"[ICON] {rel}::{key}: 图标 `{icon_id}` 要求提供 `|value=...` 参数")

    # Verify icons.json altText has NO nested [icon:...]
    for icon_id, idef in icon_map.items():
        alt = idef.get("altText")
        if isinstance(alt, dict) and alt.get("key") in all_templates:
            alt_rel, alt_tmpl = all_templates[alt["key"]]
            if "[icon:" in alt_tmpl:
                errors.append(f"[ALT] core/presentation/icons.json::{icon_id} altText `{alt['key']}` ({alt_rel}) 禁止嵌套 `[icon:...]`")

    return all_templates


def lint_player_details(all_templates, errors):
    forbidden_timings = (
        "[icon:core:timing.immediate]",
        "[icon:core:timing.quick_action]",
        "[icon:core:timing.special_action]",
    )
    single_timings = (
        "[icon:core:timing.remaining_game]",
        "[icon:core:timing.score_settlement]",
    )

    def check_template(source_rel, label, key, allow_timing=True):
        if not key or key not in all_templates:
            errors.append(f"[DETAIL-REF] {source_rel} ({label}): 引用模板缺失 `{key}`")
            return
        _, tmpl = all_templates[key]
        for bad in forbidden_timings:
            if bad in tmpl:
                errors.append(f"[DETAIL-PURITY] {source_rel} ({label} -> {key}): 详细条目禁止塞入 `{bad}`")
        timing_count = sum(tmpl.count(t) for t in single_timings)
        limit = 1 if allow_timing else 0
        if timing_count > limit:
            errors.append(f"[DETAIL-TIMING] {source_rel} ({label} -> {key}): 单条详细条目剩余游戏/分数结算时图标数={timing_count}，超过上限 {limit}")

    roots = [
        os.path.join(REPO_ROOT, "Assets", "StreamingAssets", "Content", "core"),
        os.path.join(REPO_ROOT, "内置DIY", "开发中"),
    ]
    for base in roots:
        if not os.path.isdir(base):
            continue
        for dp, dns, fns in os.walk(base):
            for fn in sorted(fns):
                if not fn.endswith(".json"):
                    continue
                p = os.path.join(dp, fn)
                rel = os.path.relpath(p, REPO_ROOT).replace("\\", "/")
                try:
                    data = json.load(open(p, encoding="utf-8"))
                except Exception:
                    continue
                if not isinstance(data, dict) or not isinstance(data.get("data"), dict):
                    continue
                pds = data["data"].get("playerDetails")
                if not isinstance(pds, list):
                    continue
                for idx, pd in enumerate(pds):
                    if not isinstance(pd, dict) or pd.get("displayCategory") != "PlayerEffect":
                        continue
                    label = f"playerDetails[{idx}]:{pd.get('abilityId') or pd.get('requiredRuleRef') or ''}"
                    ref = pd.get("effectTextRef")
                    if isinstance(ref, dict) and ref.get("key"):
                        check_template(rel, label, ref["key"], allow_timing=True)
                    agg = pd.get("ruleAggregation")
                    if isinstance(agg, dict):
                        if agg.get("baseTemplateKey"):
                            check_template(rel, label + ".base", agg["baseTemplateKey"], allow_timing=True)
                        for v_idx, v in enumerate(agg.get("templateVariants") or []):
                            if isinstance(v, dict) and v.get("templateKey"):
                                check_template(rel, f"{label}.variant[{v_idx}]", v["templateKey"], allow_timing=True)
                        for c_idx, c in enumerate(agg.get("appendedClauses") or []):
                            if isinstance(c, dict) and isinstance(c.get("textRef"), dict) and c["textRef"].get("key"):
                                check_template(rel, f"{label}.clause[{c_idx}]", c["textRef"]["key"], allow_timing=False)


def lint_csharp_sources(errors):
    yc_root = os.path.join(REPO_ROOT, "Assets", "YC")
    scan_dirs = ["Domain", "Application", "Infrastructure", "Presentation"]
    for sub in scan_dirs:
        base = os.path.join(yc_root, sub)
        if not os.path.isdir(base):
            continue
        for dp, dns, fns in os.walk(base):
            for fn in sorted(fns):
                if not fn.endswith(".cs"):
                    continue
                p = os.path.join(dp, fn)
                rel = os.path.relpath(p, REPO_ROOT).replace("\\", "/")
                lines = open(p, encoding="utf-8", errors="ignore").readlines()
                for idx, line in enumerate(lines, 1):
                    stripped = line.strip()
                    if stripped.startswith("//") or stripped.startswith("*"):
                        continue
                    # Check \uXXXX CJK escapes in Presentation UI controllers
                    if sub == "Presentation" and UNICODE_CJK_ESCAPE_PATTERN.search(line):
                        errors.append(f"[CS-ESCAPE] {rel}:{idx}: Presentation 源码禁止使用 \\uXXXX 硬编码中文")
                    # Check forbidden terms (both UTF-8 and decoded \uXXXX)
                    decoded = decode_unicode_escapes(line)
                    for term, advice in FORBIDDEN_TERMS_ALL:
                        if term in decoded:
                            # Allow BotCandidateAdapter regex compatibility pattern
                            if fn == "BotCandidateAdapter.cs" or (term == "源石碎片" and "源石碎片.png" in decoded):
                                continue
                            # Allow FacilityBuildDialogView comment or protocol keys if any
                            errors.append(f"[CS-TERM] {rel}:{idx}: 含禁用术语 `{term}` ({advice})")


def lint_core_lua(errors):
    lua_root = os.path.join(REPO_ROOT, "Assets", "StreamingAssets", "Content", "core", "lua")
    cjk_pat = re.compile(r"[\u4e00-\u9fff]")
    for dp, dns, fns in os.walk(lua_root):
        for fn in sorted(fns):
            if not fn.endswith(".lua"):
                continue
            p = os.path.join(dp, fn)
            rel = os.path.relpath(p, REPO_ROOT).replace("\\", "/")
            if rel in LUA_CHINESE_ALLOWLIST_FILES:
                continue
            raw = open(p, encoding="utf-8").read()
            cleaned = strip_lua_comments(raw)
            for idx, line in enumerate(cleaned.splitlines(), 1):
                if cjk_pat.search(line):
                    errors.append(f"[LUA-CJK] {rel}:{idx}: Core Lua 非注释代码禁止硬编码中文 -> `{line.strip()[:80]}`")


def lint_schema_alignment(errors):
    schema_path = os.path.join(REPO_ROOT, "内置DIY", "文档", "diy-pack.schema.json")
    if os.path.isfile(schema_path):
        txt = open(schema_path, encoding="utf-8").read()
        if "^[a-z0-9]" in txt:
            errors.append("[SCHEMA-ALIGN] 内置DIY/文档/diy-pack.schema.json 仍允许 packId 以数字开头，未与 KeyPattern 对齐")
    manifest_cs = os.path.join(REPO_ROOT, "Assets", "YC", "Infrastructure", "Lua", "DiyPackManifest.cs")
    if os.path.isfile(manifest_cs):
        txt = open(manifest_cs, encoding="utf-8").read()
        if '^[a-z0-9]' in txt:
            errors.append("[SCHEMA-ALIGN] DiyPackManifest.cs 仍允许 packId 以数字开头，未与 KeyPattern 对齐")


def main():
    errors = []
    icon_map = load_core_icons(errors)
    all_templates = lint_presentation_files(icon_map, errors)
    lint_player_details(all_templates, errors)
    lint_csharp_sources(errors)
    lint_core_lua(errors)
    lint_schema_alignment(errors)

    if errors:
        print(f"LINT FAILED: 发现 {len(errors)} 处问题：")
        for e in errors[:100]:
            print("  " + e)
        if len(errors) > 100:
            print(f"  ... 以及另外 {len(errors) - 100} 处问题")
        return 1
    print("LINT PASSED: 0 errors (schema / 术语 / 转译语法 / 图标引用 / 详细条目纯度与单时机 / C# 转义 / Core Lua 中文 / PackId 对齐全部通过).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
