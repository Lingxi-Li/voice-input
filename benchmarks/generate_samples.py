"""Generate deterministic 16 kHz mono float32 PCM speech fixtures using offline Windows TTS.

Generated .pcm files are ignored by git (*.pcm) and stored under benchmarks/samples/
by default so anyone can reproduce Stage 1 equivalence and latency benchmarks locally.
"""

from __future__ import annotations

import argparse
import subprocess
import tempfile
import wave
from pathlib import Path

import numpy as np

DEFAULT_OUT_DIR = Path(__file__).resolve().parent / "samples"
VOICE_NAME = "Microsoft Huihui Desktop"

# Realistic Chinese/English utterances exercising ITN, adjust_space, phoneme hotwords,
# hot-rule.txt regexes, short vs long trailing-punctuation stripping, and >68s segmentation.
CLIP_TEXTS: dict[str, tuple[str, int]] = {
    # (text, rate) - Short clip (~2s): <= 8 semantic units, hotword aliases.
    "short": (
        "测试千问3ASR和克劳德。",
        3,
    ),
    # Medium clip (~6s): > 8 semantic units (tests dual text_normal vs text_stripped),
    # ITN numbers, hot-rule.txt units (mAh, V, Hz), CJK-Latin spacing, hotword.
    "medium": (
        "今天用克劳德测试五千毫安时电池、两百二十伏特和六十赫兹，并检查 API 状态。",
        2,
    ),
    # Long clip (~72s): exceeds the 68s segmentation trigger (64s window / 60s hop / >=8s tail),
    # verifying multi-segment overlap merging, ITN, hotwords, and regex rules.
    "long": (
        " ".join(
            [
                "这是一段用于验证本地离线语音听写系统长语音分段和重叠拼接能力的技术说明。",
                "系统采用双进程架构，前台使用桌面托盘管理生命周期，后台常驻千问3ASR模型。",
                "当单次录音时长达到六十八秒时，后台会自动切分前六十四秒进行解码，并将缓冲区推进六十秒。",
                "在文本后处理阶段，系统依次执行中文数字转换、中英文空格调整、简体规范化以及音素热词替换。",
                "例如我们常用的开发工具包括克劳德、PyTorch、TensorRT、DirectML、TensorFlow 和 Kusto。",
                "硬件参数测试显示，这块电池的容量为五千毫安时，工作电压为二百二十伏特，交流频率为五十赫兹。",
                "另外在服务端部署时，我们还会对比欧拉玛和本地 Vulkan 显卡推理的延迟表现，关注百分之五十和百分之九十五分位耗时。",
                "以上就是全部七十秒长语音分段测试内容，测试到此顺利结束。",
            ]
        ),
        1,
    ),
}


def _synthesize_wav(text: str, wav_path: Path, voice_name: str, rate: int) -> None:
    """Invoke Windows System.Speech offline TTS to write a 16 kHz 16-bit mono WAV file."""
    ps_script = r"""
param([string]$VoiceName, [int]$Rate, [string]$OutPath, [string]$TextPath)
Add-Type -AssemblyName System.Speech
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $synth.SelectVoice($VoiceName)
} catch {
    # Fallback to first zh-CN voice if the exact voice name is absent.
    $zhVoice = $synth.GetInstalledVoices() | Where-Object { $_.VoiceInfo.Culture.Name -eq 'zh-CN' } | Select-Object -First 1
    if ($zhVoice) { $synth.SelectVoice($zhVoice.VoiceInfo.Name) }
}
$synth.Rate = $Rate
$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
    16000,
    [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,
    [System.Speech.AudioFormat.AudioChannel]::Mono
)
$synth.SetOutputToWaveFile($OutPath, $fmt)
$text = Get-Content -Raw -Encoding UTF8 -Path $TextPath
$synth.Speak($text)
$synth.SetOutputToNull()
$synth.Dispose()
"""
    with tempfile.NamedTemporaryFile("w", suffix=".txt", encoding="utf-8", delete=False) as tf:
        tf.write(text)
        text_path = Path(tf.name)
    try:
        with tempfile.NamedTemporaryFile("w", suffix=".ps1", encoding="utf-8", delete=False) as pf:
            pf.write(ps_script)
            ps_path = Path(pf.name)
        try:
            subprocess.run(
                [
                    "powershell",
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-File",
                    str(ps_path),
                    "-VoiceName",
                    voice_name,
                    "-Rate",
                    str(rate),
                    "-OutPath",
                    str(wav_path),
                    "-TextPath",
                    str(text_path),
                ],
                check=True,
                capture_output=True,
                text=True,
            )
        finally:
            ps_path.unlink(missing_ok=True)
    finally:
        text_path.unlink(missing_ok=True)


def _wav_to_float32_pcm(wav_path: Path, pcm_path: Path) -> float:
    with wave.open(str(wav_path), "rb") as wf:
        assert wf.getnchannels() == 1, f"Expected mono WAV, got {wf.getnchannels()} channels"
        assert wf.getframerate() == 16000, f"Expected 16000 Hz WAV, got {wf.getframerate()} Hz"
        assert wf.getsampwidth() == 2, f"Expected 16-bit PCM WAV, got {wf.getsampwidth()} bytes/sample"
        raw = wf.readframes(wf.getnframes())

    int16_samples = np.frombuffer(raw, dtype="<i2")
    float32_samples = (int16_samples.astype(np.float32) / 32768.0).astype("<f4")
    pcm_path.write_bytes(float32_samples.tobytes())
    return float(float32_samples.size) / 16000.0


def generate_all(out_dir: Path, voice_name: str = VOICE_NAME) -> dict[str, float]:
    out_dir.mkdir(parents=True, exist_ok=True)
    durations: dict[str, float] = {}
    for name, (text, rate) in CLIP_TEXTS.items():
        with tempfile.NamedTemporaryFile(suffix=".wav", delete=False) as wf:
            wav_path = Path(wf.name)
        try:
            _synthesize_wav(text, wav_path, voice_name=voice_name, rate=rate)
            pcm_path = out_dir / f"{name}.pcm"
            dur = _wav_to_float32_pcm(wav_path, pcm_path)
            durations[name] = dur
            print(f"Generated {pcm_path.name}: {dur:.2f}s ({pcm_path.stat().st_size} bytes)")
        finally:
            wav_path.unlink(missing_ok=True)
    return durations


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate deterministic 16 kHz float32 PCM test clips.")
    parser.add_argument("--out-dir", type=Path, default=DEFAULT_OUT_DIR)
    parser.add_argument("--voice", default=VOICE_NAME)
    args = parser.parse_args()
    generate_all(args.out_dir, voice_name=args.voice)


if __name__ == "__main__":
    main()
