# -*- coding: utf-8 -*-
"""Single source of truth for the JEPA video: shots, subtitles, visuals."""

W, H, FPS = 1080, 1920, 30
GAP = 0.18          # silence between shots (seconds)
VOICE = "Chinese (Mandarin)_Sincere_Adult"
SPEED = 1.18

# kind: card | image | video
#   card  -> rendered PNG by render_cards.py (card_id)
#   image -> still image, blur-fill into vertical frame (img, optional crop)
#   video -> source clip (src, t_in, t_out); speed auto-computed to fit audio
SHOTS = [
    dict(id=1, kind="image", img="x-post-sunhan.png", zoom=1.0,
         sub="昨天，浙大一个读博一的男生，在 X 上发了句话，就一句：\n“我已经彻底解决了 JEPA。”",
         tts="昨天，浙大一个读博一的男生，在 X 上发了句话，就一句，我已经彻底解决了 JEPA。"),
    dict(id=2, kind="image", img="x-post-sunhan.png", zoom=1.12,
         sub="一下引起全网轰动。",
         tts="一下引起全网轰动。"),
    dict(id=3, kind="image", img="x-reply-lecun.png", zoom=1.0,
         sub="图灵奖得主、JEPA 的提出者杨立昆，\n也在评论区表示关注了。",
         tts="图灵奖得主、JEPA 的提出者杨立昆，也在评论区表示关注了。"),
    dict(id=4, kind="image", img="frames/x-reply-wrongpath.png", zoom=1.0,
         sub="他还补了句更狠的：\n现在大模型这条路，是错的。",
         tts="他还补了句更狠的，现在大模型这条路，是错的。"),

    dict(id=5, kind="video", src="x-video-2-18s.mp4", t_in=0.0, t_out=3.0,
         sub="今天下午他放了两段真机视频。",
         tts="今天下午他放了两段真机视频。"),
    dict(id=6, kind="video", src="x-video-2-18s.mp4", t_in=3.0, t_out=17.7,
         sub="两台机械臂，一台抓起红色方块递给另一台，\n另一台接过去，放到蓝色目标上。",
         tts="两台机械臂，一台抓起红色方块递给另一台，另一台接过去，放到蓝色目标上。"),
    dict(id=7, kind="video", src="x-video-1-11s.mp4", t_in=1.0, t_out=11.0,
         sub="第二段，有人伸手把方块挪走，\n机器人照样找回去、抓起来、递出去。",
         tts="第二段，有人伸手把方块挪走，机器人照样找回去、抓起来、递出去。"),
    dict(id=8, kind="video", src="x-video-2-18s.mp4", t_in=9.0, t_out=12.0,
         sub="这种“一手交一手”，是机器人里的硬骨头。",
         tts="这种一手交一手，是机器人里的硬骨头。"),
    dict(id=9, kind="video", src="x-video-2-18s.mp4", t_in=3.0, t_out=9.0,
         note="只见过 10+ 条仿真示范 · 真机零样本（作者自称）",
         sub="据他自己说，这模型只在仿真里见过十几条示范，\n真机一次没练过。",
         tts="据他自己说，这模型只在仿真里见过十几条示范，真机一次没练过。"),

    dict(id=10, kind="card", card_id="jepa_title",
         sub="那 JEPA 是个啥？",
         tts="那 JEPA 是个啥？"),
    dict(id=11, kind="card", card_id="next_token",
         sub="现在的大模型，说白了就是猜下一个字。",
         tts="现在的大模型，说白了就是猜下一个字。"),
    dict(id=12, kind="card", card_id="latent_predict",
         sub="JEPA 不猜字，它先把画面压成一串数字，\n再猜这串数字怎么变。",
         tts="JEPA 不猜字，它先把画面压成一串数字，再猜这串数字怎么变。"),
    dict(id=13, kind="card", card_id="consequence",
         sub="差在哪？差在会不会算后果。",
         tts="差在哪？差在会不会算后果。"),
    dict(id=14, kind="card", card_id="cup_llm",
         sub="你问大模型“杯子掉地上会怎样”，\n它能写一大段，但那是照着文字规律猜的。",
         tts="你问大模型，杯子掉地上会怎样，它能写一大段，但那是照着文字规律猜的。"),
    dict(id=15, kind="card", card_id="cup_jepa",
         sub="JEPA 是先在脑子里把后果过一遍，\n再决定动不动手。",
         tts="JEPA 是先在脑子里把后果过一遍，再决定动不动手。"),
    dict(id=16, kind="image", img="frames/v2-09.5s.jpg", zoom=1.0,
         sub="所以大模型很会聊天，\n一装到机器人身上就露馅。",
         tts="所以大模型很会聊天，一装到机器人身上就露馅。"),

    dict(id=17, kind="card", card_id="three_issues",
         sub="过去几年，JEPA 卡在三件事上：\n表征坍塌、规模上不去、图像语音文字捏不到一起。",
         tts="过去几年，JEPA 卡在三件事上，表征坍塌、规模上不去、图像语音文字捏不到一起。"),
    dict(id=18, kind="card", card_id="three_issues_checked",
         sub="他说后两件已经初步做出来了。",
         tts="他说后两件已经初步做出来了。"),
    dict(id=19, kind="card", card_id="params",
         sub="这次据他自己说，模型只有一千八百万参数。\nYOLO 的中等模型，大概就有两千万。",
         tts="这次据他自己说，模型只有一千八百万参数。YOLO 的中等模型，大概就有两千万。"),

    dict(id=20, kind="card", card_id="comments",
         sub="评论区已经吵翻了，有人说这是物理 AI 的重大革新，\n有人说这就是幻觉。",
         tts="评论区已经吵翻了，有人说这是物理 AI 的重大革新，有人说这就是幻觉。"),
    dict(id=21, kind="card", card_id="nothing_yet",
         sub="不过到现在，论文没有，代码没有，权重也没有。",
         tts="不过到现在，论文没有，代码没有，权重也没有。"),
    dict(id=22, kind="card", card_id="evidence",
         sub="所以最准确的说法是：\n有人说他解决了，证据还在路上。",
         tts="所以最准确的说法是，有人说他解决了，证据还在路上。"),
    dict(id=23, kind="video", src="x-video-2-18s.mp4", t_in=12.5, t_out=17.7,
         sub="要是这条路真走通了，\n机器人就不用等云端了，网一卡也不抓瞎。",
         tts="要是这条路真走通了，机器人就不用等云端了，网一卡也不抓瞎。"),
    dict(id=24, kind="card", card_id="outro",
         sub="等真开源了，我第一时间测。",
         tts="等真开源了，我第一时间测。"),
]
