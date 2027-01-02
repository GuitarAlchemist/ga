"""Builds data/steel.gag or data/nylon.gag from the publisher's 24-bit WAV files (see ../README.md).

    OPENBLAS_NUM_THREADS=1 python3 build.py steel <folder of WAV files> steel.gag

Reads only the notes marked `table` in notes.tsv. About ten minutes per guitar on four cores."""

import hashlib, os, struct, sys
from multiprocessing import Pool
import numpy as np, soundfile as sf
from scipy.sparse import coo_matrix, diags, vstack
from scipy.sparse.linalg import lsqr
from partials import SR, analyse, clean, extras, onset, synth

S = ["LowE", "A", "D", "G", "B", "HighE"]
OPEN = [40, 45, 50, 55, 59, 64]


def eng(P):
    return sum(a * a / (2 * d + 4) for _, d, a, _ in P) ** 0.5


def fit_body(T, lam=1.0):
    """partial level = note gain + smooth trend per string and layer (by partial number) + one body curve shared by all notes (by frequency)"""
    kn = np.geomspace(75, 9000, 110)
    lk = np.log(kn)
    rows = []
    keys = sorted(T)
    for i, k in enumerate(keys):
        for n, f, P, e, top in T[k]["P"]:
            if n <= 40 and f < 9000:
                rows.append((i, S.index(k[0]) * 3 + k[1] - 1, n, f, np.log(eng(P) + 1e-9)))
    R = np.array(rows)
    ni = len(keys)
    ng = 18
    nn = 12
    na = np.array([1, 2, 3, 4, 5, 6, 8, 10, 13, 18, 26, 40.0])

    def interp(x, g):
        j = np.clip(np.searchsorted(g, x) - 1, 0, len(g) - 2)
        w = (x - g[j]) / (g[j + 1] - g[j])
        return j, np.clip(w, 0, 1)

    M = len(R)
    r = np.arange(M)
    j1, w1 = interp(np.log(R[:, 2]), np.log(na))
    j2, w2 = interp(np.log(R[:, 3]), lk)
    g = R[:, 1].astype(int)
    c0 = 0
    c1 = ni
    c2 = ni + ng * nn
    nc = c2 + len(kn)
    A = coo_matrix(
        (
            np.r_[np.ones(M), 1 - w1, w1, 1 - w2, w2],
            (
                np.r_[r, r, r, r, r],
                np.r_[R[:, 0].astype(int), c1 + g * nn + j1, c1 + g * nn + j1 + 1, c2 + j2, c2 + j2 + 1],
            ),
        ),
        (M, nc),
    ).tocsr()
    y = R[:, 4].copy()
    reg = []
    d = np.full(nc, 0.05)
    d[c2:] = lam * 0.3
    reg = diags(d).tocsr()
    k = len(kn) - 1
    D = coo_matrix(
        (
            np.r_[-np.ones(k), np.ones(k)] * lam,
            (np.r_[np.arange(k), np.arange(k)], np.r_[c2 + np.arange(k), c2 + 1 + np.arange(k)]),
        ),
        (k, nc),
    ).tocsr()
    W = np.ones(M)
    for _ in range(4):
        s = lsqr(vstack([diags(W) @ A, reg, D]), np.r_[W * (y - y.mean()), np.zeros(nc + k)], iter_lim=400)[0]
        e = np.abs(y - y.mean() - A @ s)
        W = 1 / np.sqrt(1 + (e / 0.7) ** 2)
    return kn, s[c2:]


IDX = [-1, -1, -1, -1, 2, 4, 6, 8]
STEP = [
    7,
    8,
    9,
    10,
    11,
    12,
    13,
    14,
    16,
    17,
    19,
    21,
    23,
    25,
    28,
    31,
    34,
    37,
    41,
    45,
    50,
    55,
    60,
    66,
    73,
    80,
    88,
    97,
    107,
    118,
    130,
    143,
    157,
    173,
    190,
    209,
    230,
    253,
    279,
    307,
    337,
    371,
    408,
    449,
    494,
    544,
    598,
    658,
    724,
    796,
    876,
    963,
    1060,
    1166,
    1282,
    1411,
    1552,
    1707,
    1878,
    2066,
    2272,
    2499,
    2749,
    3024,
    3327,
    3660,
    4026,
    4428,
    4871,
    5358,
    5894,
    6484,
    7132,
    7845,
    8630,
    9493,
    10442,
    11487,
    12635,
    13899,
    15289,
    16818,
    18500,
    20350,
    22385,
    24623,
    27086,
    29794,
    32767,
]


def adpcm(x, idx0):
    p, i = 0, idx0
    out = []
    rec = []
    for v in x:
        s = STEP[i]
        d = int(v) - p
        c = 0
        if d < 0:
            c = 8
            d = -d
        q = s >> 3
        if d >= s:
            c |= 4
            d -= s
            q += s
        if d >= s >> 1:
            c |= 2
            d -= s >> 1
            q += s >> 1
        if d >= s >> 2:
            c |= 1
            q += s >> 2
        p = max(-32768, min(32767, p - q if c & 8 else p + q))
        i = max(0, min(88, i + IDX[c & 7]))
        out.append(c)
        rec.append(p)
    return out, np.array(rec)


def u16(v):
    return max(0, min(65535, int(round(v))))


def pole(w, d, a, ph, first):
    return struct.pack(
        "<fHHHB",
        w / 2 / np.pi,
        u16(np.log(d / 0.1) / 1e-4),
        u16((20 * np.log10(max(a, 1e-10)) + 200) / 0.004),
        u16((ph % (2 * np.pi)) / (2 * np.pi) * 65535),
        first,
    )


def write(T, path):
    """the .gag file: format in ../src/lib.rs, `Guitar::parse`"""
    H = fit_body(T)
    pk = max(d["pk"] for d in T.values())
    snr = []
    out = (
        b"GAG1"
        + struct.pack("<HHff", len(T), len(H[0]), H[0][0], H[0][-1])
        + struct.pack("<f", 1 / pk)
        + b"".join(struct.pack("<h", int(round(v * 8.686 * 100))) for v in H[1])
    )
    for k in sorted(T, key=lambda k: (S.index(k[0]), k[1], k[2])):
        d = T[k]
        F = np.array([p[1] for p in d["P"]])
        mov = []
        fix = []
        for _, f, Q, _, _ in d["P"]:
            Q = sorted(Q, key=lambda q: abs(q[0] / 2 / np.pi - f))
            mov += [pole(*q, i == 0) for i, q in enumerate(Q)]
        for _, f, Q, _, _ in d["ex"]:
            Q = sorted(Q, key=lambda q: abs(q[0] / 2 / np.pi - f))
            (mov if np.abs(F / f - 1).min() < 0.03 else fix).append(
                b"".join(pole(*q, 2 if i == 0 else 0) for i, q in enumerate(Q))
            )
        mb = b"".join(mov)
        fb = b"".join(fix)
        r = d["r"][: int(0.3 * SR)].astype(float).copy()
        n = int(0.4 * len(r))
        r[-n:] *= np.cos(np.linspace(0, np.pi / 2, n)) ** 2
        m = np.abs(r).max()
        x = np.round(r / m * 32000)
        best = min((((adpcm(x[:600], i)[1] - x[:600]) ** 2).sum(), i) for i in range(0, 89, 8))
        c, rec = adpcm(x, best[1])
        snr.append(10 * np.log10((x**2).sum() / ((x - rec) ** 2).sum()))
        c += [0] * (len(c) % 2)
        by = bytes(c[i] | c[i + 1] << 4 for i in range(0, len(c), 2))
        out += (
            struct.pack(
                "<BBBBfffHHfHBB",
                S.index(k[0]),
                k[1],
                k[2],
                0,
                d["f0"],
                d["g"][0],
                d["g"][1],
                len(mb) // 11,
                len(fb) // 11,
                m / 32000,
                len(r),
                best[1],
                0,
            )
            + mb
            + fb
            + by
        )
    open(path, "wb").write(out)
    print(
        path,
        len(T),
        "notes",
        len(out),
        "bytes, remainder kept at %.1f dB (worst %.1f)" % (np.median(snr), min(snr)),
        hashlib.sha256(out).hexdigest(),
    )


def measure(job):
    """one recording -> its partials, extra modes and what is left of the attack"""
    path, string, layer, fret, gain = job
    x, sr = sf.read(path)
    assert sr == SR, path
    x = clean((x.mean(1) * gain).astype(np.float32).astype(float))
    x = x[onset(x) :]
    m = OPEN[S.index(string)] + fret
    f0, B, P, g = analyse(x, m)
    r = x - synth(P, len(x), g)
    pk = float(abs(x).max())
    ex = extras(r, pk=pk)
    r -= synth(ex, len(x))
    return (string, layer, fret), dict(
        f0=f0, P=P, g=g, ex=ex, r=r[: int(0.42 * SR)].astype(np.float32), pk=pk
    )


def main(guitar, folder, out):
    here = os.path.dirname(os.path.abspath(__file__))
    jobs = []
    # The steel notes were first mixed at constant power; kept so that the file rebuilds the same, but for rounding.
    gain = 2**0.5 if guitar == "steel" else 1.0
    for l in open(os.path.join(here, "notes.tsv")):
        if l.startswith(guitar):
            _, s, v, f, role, name = l.split()
            jobs += [(os.path.join(folder, name), s, int(v), int(f), gain)] * (role == "table")
    with Pool() as p:
        write(dict(p.imap_unordered(measure, jobs)), out)


if __name__ == "__main__":
    main(*sys.argv[1:4])
