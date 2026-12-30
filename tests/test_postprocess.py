"""Comprehensive unit tests for exact post-processing pipeline parity."""

from __future__ import annotations

from pathlib import Path

from worker.config import PostprocessConfig
from worker.postprocess import (
    PostProcessor,
    count_semantic_units,
    merge_segment_text,
    strip_trailing_punc,
)
from worker.postprocess.chinese_itn import chinese_to_num
from worker.postprocess.format_tools import adjust_space
from worker.postprocess.hotword import PhonemeCorrector, RuleCorrector
from worker.postprocess.zhconv import convert as zhconv_convert

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_HOT_PATH = REPO_ROOT / "config" / "hot.txt"
DEFAULT_RULE_PATH = REPO_ROOT / "config" / "hot-rule.txt"


def _make_default_postprocessor() -> PostProcessor:
    cfg = PostprocessConfig(
        format_num=True,
        format_spell=True,
        traditional_convert=True,
        traditional_locale="zh-hans",
        hot_enabled=True,
        hot_thresh=0.85,
        hot_similar=0.6,
        hot_rule_enabled=True,
        hot_path=DEFAULT_HOT_PATH,
        hot_rule_path=DEFAULT_RULE_PATH,
        trash_punc="，。,.",
        trash_punc_thresh=8,
    )
    return PostProcessor(cfg, load_files=True)


def test_segment_cleanup_and_overlap_merging() -> None:
    merged = ""
    merged = merge_segment_text(merged, "  今天@@天气   非常不错，我们准备去公园散步。 ")
    assert merged == "今天天气 非常不错，我们准备去公园散步。"

    merged = merge_segment_text(merged, "我们准备去公园散步，顺便买杯咖啡。")
    assert merged == "今天天气 非常不错，我们准备去公园散步，顺便买杯咖啡。"

    # When no overlap exists, concatenate directly.
    no_overlap = merge_segment_text("第一句话。", "完全不同的第二句话。")
    assert no_overlap == "第一句话。完全不同的第二句话。"


def test_chinese_itn_conversions_and_guards() -> None:
    assert chinese_to_num("百分之三十") == "30%"
    assert chinese_to_num("三分之二") == "2/3"
    assert chinese_to_num("一比三") == "1:3"
    assert chinese_to_num("二零二五年十月三日") == "2025年10月3日"
    assert chinese_to_num("十二点三十分") == "12:30"
    assert chinese_to_num("幺九二点幺六八点幺点幺") == "192.168.1.1"
    assert chinese_to_num("负五") == "-5"
    assert chinese_to_num("三五百米") == "300~500米"
    # Guarded idioms and approximate expressions must remain untouched.
    assert chinese_to_num("万一失败了怎么办") == "万一失败了怎么办"
    assert chinese_to_num("一心一意做好") == "一心一意做好"
    assert chinese_to_num("来了几个人") == "来了几个人"


def test_adjust_space_cjk_latin_and_acronyms() -> None:
    assert adjust_space("这是hello世界") == "这是 hello 世界"
    assert adjust_space("文件在C盘Windows目录下") == "文件在 C 盘 Windows 目录下"
    assert adjust_space("C R D monitors") == "CRD monitors"
    assert adjust_space("check the A P I, then check H T T P status") == "check the API, then check HTTP status"
    assert adjust_space("查看Azure A P I Management的状态") == "查看 Azure API Management 的状态"
    assert adjust_space("试一下F P16和F P 32") == "试一下 FP16 和 FP32"
    assert adjust_space("use F P16 and F P 32") == "use FP16 and FP32"
    assert adjust_space("A P I 12 34") == "API 12 34"
    assert adjust_space("check A P I 12 34 and H T T P 404") == "check API 12 34 and HTTP 404"
    assert adjust_space("打开C O M F Y和A S R模型") == "打开 COMFY 和 ASR 模型"
    assert adjust_space("调用A P I和H T T P接口") == "调用 API 和 HTTP 接口"
    assert adjust_space("测试千问3A S R和克劳德。") == "测试千问 3ASR 和克劳德。"
    # Preserve standalone technical tokens and non-3+ uppercase pairs.
    assert adjust_space("compare A B C# and A B C++ versions") == "compare A B C# and A B C++ versions"
    assert adjust_space("check TCP/I P V and A P I, please") == "check TCP/I P V and API, please"
    assert adjust_space("100%的安全") == "100%的安全"
    # Never merge ordinary English phrases or separate numbers.
    assert adjust_space("这是 a test 测试") == "这是 a test 测试"
    assert adjust_space("修复 a bug 问题") == "修复 a bug 问题"
    assert adjust_space("选择 a 1 选项") == "选择 a 1 选项"
    assert adjust_space("使用 a GPU 加速") == "使用 a GPU 加速"
    assert adjust_space("这是 A test 用例") == "这是 A test 用例"
    assert adjust_space("我说 I am 测试") == "我说 I am 测试"
    assert adjust_space("我说 I think 测试") == "我说 I think 测试"
    assert adjust_space("我说 I have 测试") == "我说 I have 测试"
    assert adjust_space("我说 I will 测试") == "我说 I will 测试"
    assert adjust_space("输入 12 34 即可") == "输入 12 34 即可"
    assert adjust_space("输入12 34即可") == "输入12 34即可"
    assert adjust_space("编号 1 2 3 完成") == "编号 1 2 3 完成"


def test_zhconv_simplified_normalization() -> None:
    assert zhconv_convert("我幹什麼不干你事。", "zh-hans") == "我干什么不干你事。"
    assert zhconv_convert("繁體中文語音識別測試", "zh-hans") == "繁体中文语音识别测试"


def test_phoneme_corrector_aliases_and_blacklists() -> None:
    corrector = PhonemeCorrector(threshold=0.85, similar_threshold=0.6)
    assert abs(corrector._coarse_threshold - 0.5) < 1e-9

    corrector.update_hotwords(
        """
# Test hotwords with aliases and context blacklists
Qwen3-ASR | 千问ASR | 千问3ASR
Claude | 克劳德 | cloud ~~~ 阿里云 | 天气 | cloud storage
Claude Code | cloud cold | cloud code
CapsWriter | Caps Rider
"""
    )

    assert corrector.correct("使用千问3ASR进行识别").text == "使用Qwen3-ASR进行识别"
    assert corrector.correct("让克劳德帮我写代码").text == "让Claude帮我写代码"
    assert corrector.correct("open cloud code now").text == "open Claude Code now"
    assert corrector.correct("use Caps Rider daily").text == "use CapsWriter daily"

    # Blacklist blocks replacement when a blacklist term appears within the context window.
    assert corrector.correct("今天天气里的 cloud 很漂亮").text == "今天天气里的 cloud 很漂亮"
    assert corrector.correct("upload to cloud storage").text == "upload to cloud storage"
    # Without blacklist context, alias still replaces.
    assert corrector.correct("ask cloud to review code").text == "ask Claude to review code"


def test_empty_hotwords_handled_cleanly(tmp_path: Path) -> None:
    corrector = PhonemeCorrector(threshold=0.85, similar_threshold=0.6)
    assert corrector.update_hotwords("AlphaTerm | 阿尔法词\n") == 1
    assert corrector.correct("使用阿尔法词。").text == "使用AlphaTerm。"

    # Comment-only and truly 0-byte empty hotword lists both clear prior entries cleanly.
    for empty_content in ("# Comments only\n\n# Another comment\n", ""):
        assert corrector.update_hotwords(empty_content) == 0
        res = corrector.correct("使用阿尔法词。")
        assert res.text == "使用阿尔法词。"
        assert res.matches == []
        assert res.similars == []

    hot_file = tmp_path / "hot.txt"
    rule_file = tmp_path / "hot-rule.txt"
    hot_file.write_text("", encoding="utf-8")
    rule_file.write_text(DEFAULT_RULE_PATH.read_text(encoding="utf-8"), encoding="utf-8")

    pp = PostProcessor(PostprocessConfig(hot_path=hot_file, hot_rule_path=rule_file), load_files=True)
    assert pp.reload_wordlists(strict=True) == (0, 5)
    assert pp.warmup() >= 0.0
    out = pp.process("測試123中文 /sil [breath]。")
    assert out.text_normal == "测试 123 中文  "
    assert out.text_stripped == "测试 123 中文  "


def test_hot_rule_engine_and_reload() -> None:
    rules = RuleCorrector()
    inline_rules = "\n".join(
        [
            "# Inline regex capability fixtures (empty-replacement rules with and without trailing spaces)",
            "毫安时 = mAh",
            "赫兹 = Hz",
            "伏特 = V",
            "负一 = -1",
            "欧拉玛 = Ollama",
            r"\/sil =",
            r"\[breath\] =   ",
            r"(^句号[，。]?)|([，。]?句号$) = 。",
            r"(^问号[，。]?)|([，。]?问号$) = ？",
            r"(?<=^)[，。]?回车[，。 ]?|(?<=回车)回车[，。 ]?|(?<=回车[，。 ])回车[，。 ]?|[，。]?回车[，。]?(?=回车)|[，。]?回车$ = \n",
            r"(?<=[\u4e00-\u9fa5])(?=-?\d) = \s",
            r"(?<=\d)(?=[\u4e00-\u9fa5]) = \s",
            r"(?<=\d%)(?=[\u4e00-\u9fa5]) = \s",
        ]
    )
    count = rules.update_rules(inline_rules)
    assert count == 13

    assert rules.substitute("电池容量5000毫安时") == "电池容量 5000mAh"
    assert rules.substitute("频率60赫兹") == "频率 60Hz"
    assert rules.substitute("电压220伏特") == "电压 220V"
    assert rules.substitute("部署欧拉玛模型") == "部署Ollama模型"
    assert rules.substitute("hello /sil [breath]world") == "hello  world"
    assert rules.substitute("负一") == "-1"
    assert rules.substitute("测试句号") == "测试。"
    assert rules.substitute("测试问号") == "测试？"
    assert rules.substitute("第一行，回车") == "第一行\n"
    assert rules.substitute("按回车键") == "按回车键"
    assert rules.substitute("提高50%性能") == "提高 50% 性能"

    # Reload replaces prior rules atomically.
    new_count = rules.update_rules("foo = bar\n")
    assert new_count == 1
    assert rules.substitute("foo 毫安时") == "bar 毫安时"


def test_default_wordlists_baseline() -> None:
    hot_corrector = PhonemeCorrector(threshold=0.85, similar_threshold=0.6)
    hot_count = hot_corrector.update_hotwords(DEFAULT_HOT_PATH.read_text(encoding="utf-8"))
    assert hot_count == 3
    assert set(hot_corrector.hotwords.keys()) == {"Kusto", "子会话", "主会话"}

    rules = RuleCorrector()
    rule_count = rules.update_rules(DEFAULT_RULE_PATH.read_text(encoding="utf-8"), strict=True)
    assert rule_count == 5

    # Universal ASR artifact removal and CJK-numeral spacing rules are active.
    assert rules.substitute("hello /sil [breath]world") == "hello  world"
    assert rules.substitute("测试123中文") == "测试 123 中文"
    assert rules.substitute("温度-5度") == "温度 -5 度"
    assert rules.substitute("提高50%性能") == "提高 50% 性能"

    # Removed upstream example/author rules must not fire.
    assert rules.substitute("电池容量5000毫安时") == "电池容量 5000 毫安时"
    assert rules.substitute("部署欧拉玛模型") == "部署欧拉玛模型"
    assert rules.substitute("测试句号") == "测试句号"
    assert rules.substitute("第一行，回车") == "第一行，回车"


def test_semantic_unit_counting_and_punctuation_stripping() -> None:
    assert count_semantic_units("测试 Python 314 代码") == 6  # 2 CJK + 1 word + 1 num + 2 CJK
    assert count_semantic_units("今天天气真不错啊。") == 8
    assert count_semantic_units("今天天气真的非常不错啊。") == 11

    # Standalone single punctuation MUST be preserved in both modes.
    for single in ("。", "，", ",", "."):
        assert strip_trailing_punc(single, "，。,.", 8, force_strip=False) == single
        assert strip_trailing_punc(single, "，。,.", 8, force_strip=True) == single

    # Strip at most one trailing punctuation character.
    assert strip_trailing_punc("你好。。", "，。,.", 8, force_strip=False) == "你好。"
    assert strip_trailing_punc("你好。。", "，。,.", 8, force_strip=True) == "你好。"

    # Non-trash punctuation is never stripped.
    assert strip_trailing_punc("你好？", "，。,.", 8, force_strip=True) == "你好？"
    assert strip_trailing_punc("你好！", "，。,.", 8, force_strip=True) == "你好！"

    # Exact threshold boundary (<= 8 strips in normal mode; > 8 keeps in normal mode).
    exact_eight = "今天天气真不错啊。"
    assert strip_trailing_punc(exact_eight, "，。,.", 8, force_strip=False) == "今天天气真不错啊"
    assert strip_trailing_punc(exact_eight, "，。,.", 8, force_strip=True) == "今天天气真不错啊"

    nine_units = "今天天气真的非常不错啊。"
    assert strip_trailing_punc(nine_units, "，。,.", 8, force_strip=False) == nine_units
    assert strip_trailing_punc(nine_units, "，。,.", 8, force_strip=True) == "今天天气真的非常不错啊"


def test_full_postprocess_pipeline_order_and_dual_output() -> None:
    pp = PostProcessor(PostprocessConfig(), load_files=False)
    pp.update_wordlists_from_text(
        hot_text="""
Qwen3-ASR | 千问ASR | 千问3ASR
Claude | 克劳德
""",
        rule_text="""
毫安时 = mAh
(^句号[，。]?)|([，。]?句号$) = 。
(?<=[\\u4e00-\\u9fa5])(?=-?\\d) = \\s
(?<=\\d)(?=[\\u4e00-\\u9fa5]) = \\s
""",
    )

    # Short sentence (<= 8 semantic units): ITN + adjust_space + zhconv + hotwords + strip + hot-rule.
    res_short = pp.process("測試一下千問3ASR。")
    assert res_short.text_normal == "测试一下Qwen3-ASR"
    assert res_short.text_stripped == "测试一下Qwen3-ASR"

    # Long sentence (> 8 semantic units): text_normal retains final period, text_stripped removes it.
    res_long = pp.process("今天我們使用克勞德測試五千毫安時電池和A P I接口。")
    assert res_long.text_normal.endswith("。")
    assert not res_long.text_stripped.endswith("。")
    assert "Claude" in res_long.text_normal
    assert "5000mAh" in res_long.text_normal
    assert "API" in res_long.text_normal
    assert res_long.text_normal[:-1] == res_long.text_stripped

    # Order verification: trailing '。' stripped BEFORE hot-rule runs, so spoken "句号" becomes "。".
    res_spoken_punc = pp.process("你好句号。")
    assert res_spoken_punc.text_normal == "你好。"
    assert res_spoken_punc.text_stripped == "你好。"

    # Standalone punctuation survives the entire pipeline.
    res_lone = pp.process("。")
    assert res_lone.text_normal == "。"
    assert res_lone.text_stripped == "。"

    # Empty input returns empty strings.
    res_empty = pp.process("")
    assert res_empty.text_normal == ""
    assert res_empty.text_stripped == ""

    # Default committed wordlists pipeline verification (3 hotwords + 5 universal rules).
    default_pp = _make_default_postprocessor()
    res_default = default_pp.process("今天我們在Kusto查詢五千條A P I日誌和子會話 /sil。")
    assert res_default.text_normal.endswith("。")
    assert not res_default.text_stripped.endswith("。")
    assert "Kusto" in res_default.text_normal
    assert "5000 条" in res_default.text_normal
    assert "API" in res_default.text_normal
    assert "子会话" in res_default.text_normal
    assert "/sil" not in res_default.text_normal
    assert res_default.text_normal[:-1] == res_default.text_stripped


def test_postprocessor_wordlist_reload_from_disk(tmp_path: Path) -> None:
    hot_file = tmp_path / "hot.txt"
    rule_file = tmp_path / "hot-rule.txt"
    hot_file.write_text("AlphaEngine | 阿尔法引擎\n", encoding="utf-8")
    rule_file.write_text("旧词 = 新词\n", encoding="utf-8")

    cfg = PostprocessConfig(hot_path=hot_file, hot_rule_path=rule_file)
    pp = PostProcessor(cfg, load_files=True)
    res1 = pp.process("启动阿尔法引擎和旧词。")
    assert res1.text_normal == "启动AlphaEngine和新词"

    hot_file.write_text("BetaEngine | 阿尔法引擎\n", encoding="utf-8")
    rule_file.write_text("旧词 = 更新词\n", encoding="utf-8")
    hot_count, rule_count = pp.reload_wordlists()
    assert (hot_count, rule_count) == (1, 1)

    res2 = pp.process("启动阿尔法引擎和旧词。")
    assert res2.text_normal == "启动BetaEngine和更新词"


def test_strict_reload_rejects_invalid_regex_and_missing_file_without_wiping_state(tmp_path: Path) -> None:
    import pytest

    hot_file = tmp_path / "hot.txt"
    rule_file = tmp_path / "hot-rule.txt"
    hot_file.write_text("AlphaEngine | 阿尔法引擎\n", encoding="utf-8")
    rule_file.write_text("旧词 = 新词\n", encoding="utf-8")

    cfg = PostprocessConfig(hot_path=hot_file, hot_rule_path=rule_file)
    pp = PostProcessor(cfg, load_files=True)

    # Invalid regex syntax or out-of-range replacement group must fail strict reload and keep prior rules.
    rule_file.write_text("(unclosed = bad\n", encoding="utf-8")
    with pytest.raises(ValueError):
        pp.reload_wordlists(strict=True)
    assert pp.process("启动阿尔法引擎和旧词。").text_normal == "启动AlphaEngine和新词"

    rule_file.write_text("(foo) = \\g<missing>\n", encoding="utf-8")
    with pytest.raises(ValueError):
        pp.reload_wordlists(strict=True)
    assert pp.process("启动阿尔法引擎和旧词。").text_normal == "启动AlphaEngine和新词"

    # Empty pattern rule must fail strict reload and preserve prior rules.
    rule_file.write_text(" = replacement\n", encoding="utf-8")
    with pytest.raises(ValueError):
        pp.reload_wordlists(strict=True)
    assert pp.process("启动阿尔法引擎和旧词。").text_normal == "启动AlphaEngine和新词"

    # Missing file on strict reload must fail and preserve previous wordlists.
    rule_file.unlink()
    with pytest.raises(FileNotFoundError):
        pp.reload_wordlists(strict=True)
    assert pp.process("启动阿尔法引擎和旧词。").text_normal == "启动AlphaEngine和新词"
