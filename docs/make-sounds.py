#!/usr/bin/env python3
"""Genera los sonidos de aviso de Mailto (shared/sounds). Son síntesis propia: sin licencias de terceros.

Uso: python3 docs/make-sounds.py
"""
import math, os, random, struct, wave

RATE = 44100
OUT = os.path.join(os.path.dirname(__file__), "..", "shared", "sounds")


def note(freq, start, length, partials, decay, attack=0.004, bend=0.0):
    """Nota percutida: suma de parciales (razón, nivel, caída relativa)."""
    def at(t):
        t -= start
        if t < 0 or t > length:
            return 0.0
        env = min(1, t / attack) * min(1, (length - t) / 0.02)
        phase = freq * (t + bend * (1 - math.exp(-t * 30)) / 30)
        return env * sum(a * math.exp(-t * decay * d) * math.sin(2 * math.pi * r * phase) for r, a, d in partials)
    return at


def click(start, level, decay, seed):
    rnd = random.Random(seed)
    noise = [rnd.uniform(-1, 1) for _ in range(4000)]
    def at(t):
        i = int((t - start) * RATE)
        return level * noise[i] * math.exp(-i / RATE * decay) if 0 <= i < len(noise) else 0.0
    return at


BELL = [(1, 1, 1), (2.0, .45, 1.4), (2.76, .3, 2.2), (5.4, .12, 4)]
GLASS = [(1, 1, 1), (2.32, .5, 1.6), (4.25, .22, 2.6), (6.63, .1, 4)]
MARIMBA = [(1, 1, 1), (3.93, .28, 3.2), (9.2, .08, 7)]
SOFT = [(1, 1, 1), (2, .18, 1.6), (3, .06, 2.4)]
PLUCK = [(k, 1 / k ** 1.25, .7 + .35 * k) for k in range(1, 9)]
WOOD = [(1, 1, 1), (2.57, .5, 1.5), (4.8, .2, 2.4)]

SOUNDS = {
    "Campana": (1.6, [note(1046.5, 0, 1.6, BELL, 3.2)]),
    "Cristal": (1.3, [note(1568, 0, 1.2, GLASS, 5), note(2093, .11, 1.19, GLASS, 5)]),
    "Marimba": (.95, [note(523.3, 0, .6, MARIMBA, 8), note(659.3, .11, .6, MARIMBA, 8), note(784, .22, .7, MARIMBA, 7)]),
    "Gota": (.5, [note(620, 0, .22, SOFT, 16, bend=-.45), note(980, .12, .36, SOFT, 14, bend=-.4)]),
    "Arpa": (1.5, [note(f, i * .07, 1.5 - i * .07, PLUCK, 3) for i, f in enumerate([392, 493.9, 587.3, 784])]),
    "Madera": (.45, [note(880, 0, .2, WOOD, 32, .001), click(0, .25, 260, 1), note(1174.7, .13, .3, WOOD, 28, .001), click(.13, .25, 260, 2)]),
    "Pulso": (.7, [note(698.5, 0, .16, SOFT, 9, .012), note(698.5, .2, .45, SOFT, 8, .012)]),
    "Horizonte": (1.7, [note(440, 0, 1.6, SOFT, 2.6, .09), note(659.3, .16, 1.54, SOFT, 2.6, .09), note(880, .32, 1.38, SOFT, 3, .09)]),
}

os.makedirs(OUT, exist_ok=True)
for name, (length, voices) in SOUNDS.items():
    s = [sum(v(i / RATE) for v in voices) for i in range(int(length * RATE))]
    # Mismo volumen percibido en todos: se iguala la energía de los 150 ms más fuertes, con tope de pico.
    win = int(.15 * RATE)
    loud = max(math.sqrt(sum(x * x for x in s[i:i + win]) / win) for i in range(0, len(s) - win, win // 3))
    gain = min(.17 / loud, .8 / max(map(abs, s)))
    fade = int(.03 * RATE)
    s = [x * gain * min(1, (len(s) - 1 - i) / fade) for i, x in enumerate(s)]
    with wave.open(os.path.join(OUT, name + ".wav"), "wb") as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(RATE)
        w.writeframes(b"".join(struct.pack("<h", round(x * 32767)) for x in s))
    print(f"{name}: {length:.2f} s, pico {max(map(abs, s)):.2f}")
