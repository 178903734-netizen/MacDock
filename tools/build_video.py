# -*- coding: utf-8 -*-
"""Build the vertical video: process voice-over, render shots, burn subtitles."""
import os, re, subprocess, sys, json
from PIL import Image, ImageFilter

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from shots import SHOTS, W, H, FPS, GAP

FF = r"C:\Users\23764\AppData\Local\Programs\Python\Python312\Lib\site-packages\imageio_ffmpeg\binaries\ffmpeg-win-x86_64-v7.1.exe"
ASSETS = r"D:\MacDock\jepa-video-assets"
BUILD = r"D:\MacDock\build"
CLIPS = os.path.join(BUILD, "clips")
AUD = os.path.join(BUILD, "aud")
CARDS = os.path.join(BUILD, "cards")
os.makedirs(CLIPS, exist_ok=True)
os.makedirs(AUD, exist_ok=True)

TEMPO = 1.22
TAIL = 0.70          # extra hold on the last shot


def run(args):
    r = subprocess.run([FF] + args, capture_output=True, text=True)
    if r.returncode != 0:
        sys.stderr.write(r.stderr[-3000:])
        raise RuntimeError("ffmpeg failed: " + " ".join(args[:6]))
    return r.stderr


def duration(path):
    err = subprocess.run([FF, "-hide_banner", "-i", path], capture_output=True, text=True).stderr
    m = re.search(r"Duration: (\d+):(\d+):(\d+\.\d+)", err)
    return int(m.group(1)) * 3600 + int(m.group(2)) * 60 + float(m.group(3))


# ------------------------------------------------------------- voice-over
def build_audio():
    """Returns (voice durations, padded per-shot wav paths)."""
    durs, raw = [], []
    for s in SHOTS:
        src = os.path.join(BUILD, "vo", "vo_%02d.mp3" % s["id"])
        dst = os.path.join(AUD, "raw_%02d.wav" % s["id"])
        trim = ("silenceremove=start_periods=1:start_threshold=-45dB:start_silence=0.03,"
                "areverse,"
                "silenceremove=start_periods=1:start_threshold=-45dB:start_silence=0.05,"
                "areverse")
        run(["-y", "-hide_banner", "-loglevel", "error", "-i", src,
             "-af", "atempo=%.3f,%s" % (TEMPO, trim),
             "-ar", "48000", "-ac", "1", dst])
        durs.append(duration(dst))
        raw.append(dst)
    return durs, raw


def pad_audio(raw, durs):
    """Pad each voice clip to exactly its shot duration so gaps land between shots."""
    out = []
    for s, src, d in zip(SHOTS, raw, durs):
        dst = os.path.join(AUD, "a_%02d.wav" % s["id"])
        run(["-y", "-hide_banner", "-loglevel", "error", "-i", src,
             "-af", "apad=whole_dur=%.3f" % d, "-t", "%.3f" % d,
             "-ar", "48000", "-ac", "1", dst])
        out.append(dst)
    return out


# ------------------------------------------------------------- still frames
def still_frame(img_path, zoom, out_png, fg_w=960):
    im = Image.open(os.path.join(ASSETS, img_path)).convert("RGB")
    bg = im.copy()
    sc = max(W / bg.width, H / bg.height)
    bg = bg.resize((int(bg.width * sc), int(bg.height * sc)), Image.LANCZOS)
    bg = bg.crop(((bg.width - W) // 2, (bg.height - H) // 2,
                  (bg.width - W) // 2 + W, (bg.height - H) // 2 + H))
    bg = bg.filter(ImageFilter.GaussianBlur(40))
    bg = Image.blend(bg, Image.new("RGB", (W, H), (8, 12, 26)), 0.72)
    fw = int(fg_w * zoom)
    fh = int(im.height * fw / im.width)
    fg = im.resize((fw, fh), Image.LANCZOS)
    bg.paste(fg, ((W - fw) // 2, 780 - fh // 2))
    bg.save(out_png)


# ------------------------------------------------------------- clips
BLUR = ("[0:v]setpts=PTS/{spd},fps={fps},split[a][b];"
        "[a]scale={w}:{h}:force_original_aspect_ratio=increase,crop={w}:{h},gblur=sigma=45[bg];"
        "[b]scale={w}:-2[fg];"
        "[bg][fg]overlay=(W-w)/2:(H-h)/2[v]")


def build_clips(shot_durs):
    for s, dur in zip(SHOTS, shot_durs):
        out = os.path.join(CLIPS, "c_%02d.mp4" % s["id"])
        if s["kind"] == "card":
            png = os.path.join(CARDS, s["card_id"] + ".png")
            run(["-y", "-hide_banner", "-loglevel", "error", "-loop", "1", "-i", png,
                 "-t", "%.3f" % dur, "-r", str(FPS),
                 "-c:v", "libx264", "-crf", "18", "-pix_fmt", "yuv420p", out])
        elif s["kind"] == "image":
            png = os.path.join(CLIPS, "still_%02d.png" % s["id"])
            still_frame(s["img"], s.get("zoom", 1.0), png)
            run(["-y", "-hide_banner", "-loglevel", "error", "-loop", "1", "-i", png,
                 "-t", "%.3f" % dur, "-r", str(FPS),
                 "-c:v", "libx264", "-crf", "18", "-pix_fmt", "yuv420p", out])
        else:
            src = os.path.join(ASSETS, s["src"])
            src_dur = s["t_out"] - s["t_in"]
            spd = src_dur / dur
            fc = BLUR.format(spd="%.4f" % spd, fps=FPS, w=W, h=H)
            run(["-y", "-hide_banner", "-loglevel", "error",
                 "-ss", "%.3f" % s["t_in"], "-t", "%.3f" % src_dur, "-i", src,
                 "-filter_complex", fc, "-map", "[v]",
                 "-t", "%.3f" % dur, "-r", str(FPS),
                 "-c:v", "libx264", "-crf", "18", "-pix_fmt", "yuv420p", out])
        print("clip %02d  %.2fs" % (s["id"], dur))


# ------------------------------------------------------------- subtitles
PUNCT = "，。：？！、"


def split_sub(text, limit=16):
    text = text.replace("“", "").replace("”", "").replace("\n", "")
    parts, cur = [], ""
    for ch in text:
        cur += ch
        if ch in PUNCT:
            parts.append(cur); cur = ""
    if cur:
        parts.append(cur)
    lines, buf = [], ""
    for p in parts:
        if len(buf) + len(p) <= limit:
            buf += p
        else:
            if buf:
                lines.append(buf)
            buf = p
    if buf:
        lines.append(buf)
    return [l.rstrip("，。：、") for l in lines if l.strip()]


def ts(t):
    h = int(t // 3600); m = int(t % 3600 // 60); s = t % 60
    return "%d:%02d:%05.2f" % (h, m, s)


def write_ass(starts, durs):
    head = """[Script Info]
ScriptType: v4.00+
PlayResX: 1080
PlayResY: 1920
WrapStyle: 2
ScaledBorderAndShadow: yes

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Sub,Microsoft YaHei,58,&H00FFFFFF,&H000000FF,&H00181818,&H96000000,-1,0,0,0,100,100,1,0,1,5,2,2,30,30,420,1
Style: Note,Microsoft YaHei,40,&H0040D0FF,&H000000FF,&H00181818,&H96000000,-1,0,0,0,100,100,1,0,1,4,2,2,60,60,1330,1
Style: Note2,Microsoft YaHei,42,&H0040D0FF,&H000000FF,&H00181818,&H96000000,-1,0,0,0,100,100,1,0,1,4,2,2,60,60,1250,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
"""
    ev = []
    for s, st, du in zip(SHOTS, starts, durs):
        lines = split_sub(s["sub"])
        total = sum(len(l) for l in lines) or 1
        t = st
        for l in lines:
            d = du * len(l) / total
            ev.append("Dialogue: 0,%s,%s,Sub,,0,0,0,,%s" % (ts(t), ts(t + d), l))
            t += d
        if s["kind"] == "video":
            ev.append("Dialogue: 1,%s,%s,Note,,0,0,0,,画面来源：孙俊涵 X 帖文（@DavidSunok47）"
                      % (ts(st), ts(st + du)))
        if s.get("note"):
            ev.append("Dialogue: 1,%s,%s,Note2,,0,0,0,,%s" % (ts(st), ts(st + du), s["note"]))
    path = os.path.join(BUILD, "subs.ass")
    with open(path, "w", encoding="utf-8") as f:
        f.write(head + "\n".join(ev) + "\n")
    return path


# ------------------------------------------------------------- main
def main():
    print("== voice-over ==")
    vo, raw = build_audio()
    durs = [d + GAP for d in vo]
    durs[-1] += TAIL
    starts, t = [], 0.0
    for d in durs:
        starts.append(t); t += d
    total = t
    print("total %.2fs" % total)
    pad_audio(raw, durs)

    print("== clips ==")
    build_clips(durs)

    print("== concat ==")
    lst = os.path.join(BUILD, "clips.txt")
    with open(lst, "w", encoding="utf-8") as f:
        for s in SHOTS:
            f.write("file '%s'\n" % os.path.join(CLIPS, "c_%02d.mp4" % s["id"]).replace("\\", "/"))
    visual = os.path.join(BUILD, "visual.mp4")
    run(["-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0",
         "-i", lst, "-c", "copy", visual])

    alst = os.path.join(BUILD, "aud.txt")
    with open(alst, "w", encoding="utf-8") as f:
        for s, d in zip(SHOTS, durs):
            p = os.path.join(AUD, "a_%02d.wav" % s["id"]).replace("\\", "/")
            f.write("file '%s'\n" % p)
    voice = os.path.join(BUILD, "voice.wav")
    run(["-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0",
         "-i", alst, "-t", "%.3f" % total, voice])

    ass = write_ass(starts, durs)

    print("== final ==")
    out = os.path.join(BUILD, "jepa-vertical.mp4")
    run(["-y", "-hide_banner", "-loglevel", "error", "-i", visual, "-i", voice,
         "-vf", "ass=subs.ass", "-c:v", "libx264", "-crf", "20", "-preset", "medium",
         "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", out])
    print("done", out, "%.2fs" % duration(out))

    bgm = os.path.join(BUILD, "bgm.mp3")
    if os.path.exists(bgm):
        out2 = os.path.join(BUILD, "jepa-vertical-bgm.mp4")
        fc = ("[1:v]ass=subs.ass[v];"
              "[2:a]volume=1.0[vo];"
              "[0:a]atrim=0:%.3f,asetpts=PTS-STARTPTS,"
              "afade=t=in:st=0:d=1.5,afade=t=out:st=%.3f:d=2.5,volume=0.10[bg];"
              "[vo][bg]amix=inputs=2:duration=first:normalize=0[a]"
              % (total, total - 2.5))
        run(["-y", "-hide_banner", "-loglevel", "error",
             "-stream_loop", "-1", "-i", bgm, "-i", visual, "-i", voice,
             "-filter_complex", fc, "-map", "[v]", "-map", "[a]",
             "-t", "%.3f" % total,
             "-c:v", "libx264", "-crf", "20", "-preset", "medium",
             "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k",
             "-movflags", "+faststart", out2])
        print("done", out2, "%.2fs" % duration(out2))

    with open(os.path.join(BUILD, "timeline.json"), "w", encoding="utf-8") as f:
        json.dump([{"id": s["id"], "start": round(st, 2), "dur": round(d, 2), "sub": s["sub"]}
                   for s, st, d in zip(SHOTS, starts, durs)], f, ensure_ascii=False, indent=2)


if __name__ == "__main__":
    os.chdir(BUILD)
    main()
