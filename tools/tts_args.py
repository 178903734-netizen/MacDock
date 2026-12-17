# -*- coding: utf-8 -*-
"""Write batch-TTS argument files for mcode-tools connector__matrix__batch_text_to_audio."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from shots import SHOTS, VOICE, SPEED

OUT = r"D:\MacDock\build\tts"
os.makedirs(OUT, exist_ok=True)

chunks = [SHOTS[i:i + 8] for i in range(0, len(SHOTS), 8)]
for ci, chunk in enumerate(chunks):
    reqs = []
    for s in chunk:
        reqs.append({
            "text": s["tts"],
            "voice_id": VOICE,
            "speed": SPEED,
            "emotion": "neutral",
            "output_file": "vo_%02d" % s["id"],
        })
    path = os.path.join(OUT, "args_%d.json" % ci)
    with open(path, "w", encoding="utf-8") as f:
        json.dump({"requests": reqs}, f, ensure_ascii=False, indent=2)
    print("wrote", path, "shots", [s["id"] for s in chunk])
