"""Clicky's Woof Juno helper: runs Underdog Woof (Voice by Underdog Woof, Underdog Non-Commercial License 1.0) for Clicky.

usage: python -I woof_helper.py <woof folder>   (the folder holding underdog_woof/ and woof_int8.npz)
stdin:  one JSON object per line, {"id": <int>, "text": "<line>"}; Woof's own normalizer reads the text.
stdout: little-endian int32 frames: (id, count) then count float32 samples at 24 kHz, one frame per Woof piece, so the
        first piece plays while the next is made; count 0 ends a line, -1 means it failed (the reason goes to stderr).
        (-1, 0) once at the start means the model is loaded and warmed up.
"""
import json, os, struct, sys, traceback

sys.path.insert(0, sys.argv[1])
import numpy as np
from underdog_woof import Woof
from underdog_woof.textsplit import split_text

out = sys.stdout.buffer


def frame(line_id, samples=None, count=None):
    if samples is None:
        out.write(struct.pack("<ii", line_id, count))
    else:
        data = np.ascontiguousarray(samples, dtype="<f4")
        out.write(struct.pack("<ii", line_id, data.size))
        out.write(data.tobytes())
    out.flush()


tts = Woof(voice="juno")
tts("Click the Save button at the top.")  # warm-up
frame(-1, count=0)

for request in sys.stdin:
    if not request.strip():
        continue
    line_id = -1
    try:
        message = json.loads(request)
        line_id = int(message["id"])
        text = tts.norm(message["text"])
        for piece in split_text(text) or [text]:  # the steps of Woof.__call__, one piece at a time
            frame(line_id, tts._piece(piece))
        frame(line_id, count=0)
    except Exception:
        traceback.print_exc(file=sys.stderr)
        sys.stderr.flush()
        frame(line_id, count=-1)
