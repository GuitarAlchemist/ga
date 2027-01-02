"""Damped partials of one recorded note."""

import numpy as np
from scipy.optimize import least_squares

SR = 48000


def clean(x):
    """rumble below 45 Hz and the fixed 15,322 Hz tone of the steel recordings out"""
    n = len(x)
    X = np.fft.rfft(x, 2 * n)
    f = np.fft.rfftfreq(2 * n, 1 / SR)
    X *= 1 / (1 + (45 / np.maximum(f, 1e-3)) ** 8) ** 0.5
    X *= 1 - np.exp(-(((f - 15322) / 12) ** 2))
    return np.fft.irfft(X, 2 * n)[:n]


def onset(x):
    e = np.sqrt(np.convolve(x**2, np.ones(48) / 48, "same"))
    pk = e[: int(0.25 * SR)].max()
    return max(0, int(np.argmax(e > 0.12 * pk)) - int(0.004 * SR))


def f0B(x, m):
    """pitch and stiffness: harmonic sum on a grid, then least squares on the peaks"""
    s = x[int(0.05 * SR) : int(0.05 * SR) + min(len(x) - 3000, int(0.7 * SR))]
    N = 1 << 19
    S = np.abs(np.fft.rfft(s * np.hanning(len(s)), N))
    hz = SR / N
    from scipy.ndimage import maximum_filter1d, percentile_filter

    q = 80
    Sd = S[: len(S) // q * q].reshape(-1, q)
    fl = np.interp(
        np.arange(len(S)),
        np.arange(len(Sd)) * q + q / 2,
        np.median(
            np.lib.stride_tricks.sliding_window_view(np.pad(np.median(Sd, 1), (20, 20), "edge"), 41), 1
        )[: len(Sd)],
    )
    L = np.log(np.maximum(maximum_filter1d(S, int(1.5 / hz) | 1) / (fl + 1e-12), 1))
    L = np.minimum(L, 4.5)
    c = 440 * 2 ** ((m - 69) / 12)
    F = c * 2 ** (np.linspace(-35, 35, 141) / 1200)
    Bs = np.r_[0, np.geomspace(5e-6, 3e-3, 90)]
    nm = max(4, min(24, int(7000 / c)))
    n = np.arange(1, nm + 1)
    w = 1 / np.sqrt(n + 2.0)
    G = F[:, None, None] * n * np.sqrt(1 + Bs[None, :, None] * n**2)
    I = np.minimum((G / hz).astype(int), len(L) - 1)
    Q = (L[I] * w).sum(2)
    i, j = np.unravel_index(Q.argmax(), Q.shape)
    f0, B = F[i], Bs[j]
    for top in (nm, nm * 2, nm * 3):
        P = []
        for k in range(1, top + 1):
            g = k * f0 * np.sqrt(1 + B * k * k)
            if g > 12000:
                break
            h = f0 * 0.07
            u, v = int((g - h) / hz), int((g + h) / hz)
            z = u + np.argmax(S[u:v])
            if S[z] < 6 * fl[z] or z in (u, v - 1):
                continue
            p, q_, r = np.log(S[z - 1 : z + 2])
            P.append((k, (z + 0.5 * (p - r) / (p - 2 * q_ + r)) * hz, np.log(S[z] / fl[z])))
        P = np.array(P)
        if len(P) < 3:
            break
        y = (P[:, 1] / P[:, 0]) ** 2
        A = np.c_[np.ones(len(P)), P[:, 0] ** 2]
        W = P[:, 2] * 1.0
        for _ in range(4):
            cc = np.linalg.lstsq(A * W[:, None], y * W, rcond=None)[0]
            r = np.abs(y - A @ cc) / y
            W = P[:, 2] * (r < 4 * np.median(r) + 1e-6)
        if cc[1] / cc[0] < -2e-5 or cc[1] / cc[0] > 4e-3:
            break
        f0, B = np.sqrt(cc[0]), max(cc[1] / cc[0], 0)
    return f0, B


def glide(x, f0, B):
    """small pitch drop shared by every partial: eps0*exp(-t/tau)"""
    N = 1
    while N < len(x) + SR // 4:
        N *= 2
    X = np.fft.fft(x, N)
    edges = [0.015, 0.03, 0.05, 0.08, 0.12, 0.18, 0.26, 0.36, 0.5, 0.7, 1.0]
    edges = [e for e in edges if e < len(x) / SR - 0.05]
    R = []
    Wt = []
    for n in range(1, 22):
        fc = n * f0 * np.sqrt(1 + B * n * n)
        if fc > 8000:
            break
        bw = min(0.8 * f0, 240.0)
        c, fs, fr = band(X, N, fc, bw)
        e = np.abs(c)
        nz = np.sqrt((e[int(0.8 * len(x) / SR * fs) : int(len(x) / SR * fs)] ** 2).mean())
        r = []
        w = []
        for a, b in zip(edges, edges[1:]):
            i, j = int(a * fs), max(int(b * fs), int(a * fs) + 2)
            z = (c[i + 1 : j + 1] * np.conj(c[i:j])).sum()
            r.append((np.angle(z) * fs / 2 / np.pi + fr) / fc)
            w.append(1.0 if e[i:j].min() > 6 * nz and a > 1 / bw else 0.0)
        R.append(r)
        Wt.append([v * np.sqrt(n) for v in w])
    R = np.array(R)
    W = np.array(Wt)
    tm = np.array([(a + b) / 2 for a, b in zip(edges, edges[1:])])
    best = (1e9, 0.0, 0.2)
    if W.sum() == 0:
        return 0.0, 0.2
    for tau in np.geomspace(0.04, 0.8, 14):
        g = np.exp(-tm / tau)
        eps = 0.0
        # r_nb = k_n + eps*g_b, robust (IRLS)
        V = W.copy()
        for _ in range(8):
            sw = V.sum(1) + 1e-12
            rm = (V * R).sum(1) / sw
            gm = (V * g).sum(1) / sw
            dr = R - rm[:, None]
            dg = g[None] - gm[:, None]
            eps = (V * dr * dg).sum() / ((V * dg * dg).sum() + 1e-12)
            q = np.abs(dr - eps * dg)
            V = W / np.maximum(q, 3e-4)
        cost = (W * np.abs(q)).sum() / W.sum()
        if cost < best[0]:
            best = (cost, eps, tau)
    return float(np.clip(best[1], 0, 0.012)), float(best[2])


def warp_t(t, eps, tau):
    return t + eps * tau * (1 - np.exp(-t / tau))


def dewarp(x, eps, tau):
    if eps < 5e-5:
        return x
    n = len(x)
    u = np.fft.irfft(np.fft.rfft(x), 4 * n) * 4
    t = np.arange(n) / SR
    s = t.copy()
    for _ in range(4):
        s = t - eps * tau * (1 - np.exp(-s / tau))
    from scipy.interpolate import CubicSpline

    p = s * 4 * SR
    i = np.clip(p.astype(int), 1, 4 * n - 3)
    f = p - i
    a, b, c, d = u[i - 1], u[i], u[i + 1], u[i + 2]
    return b + 0.5 * f * (c - a + f * (2 * a - 5 * b + 4 * c - d + f * (3 * (b - c) + d - a)))


def band(X, N, fc, bw):
    """complex envelope around fc, decimated"""
    hz = SR / N
    k0 = int(round(fc / hz))
    h = int(bw / 2 / hz)
    M = 1
    while M < 4 * h:
        M *= 2
    k = np.arange(-h, h + 1)
    w = np.cos(np.clip((np.abs(k) / h - 0.5) / 0.5, 0, 1) * np.pi / 2) ** 2
    idx = k0 + k
    ok = (idx > 0) & (idx < len(X))
    Y = np.zeros(M, complex)
    Y[k[ok] % M] = X[idx[ok]] * w[ok]
    return np.fft.ifft(Y) * M / N * 2, SR * M / N, k0 * hz


def dfloor(f):
    return max(
        0.15, 0.3 * f / 1000
    )  # slowest decay allowed: a high partial that never dies is microphone hiss


def basis(p, t):
    return np.exp(np.outer(t, p))


def fit_poles(c, fs, t0, t1, noise, K, dmin=0.15):
    i0, i1 = int(np.ceil(t0 * fs)), int(t1 * fs)
    y = c[i0:i1]
    t = np.arange(i0, i1) / fs
    if len(y) < 4 * K + 6:
        return None
    step = max(1, len(y) // 400)
    L = len(y) // 2
    L = min(L, 200)
    H = np.lib.stride_tricks.sliding_window_view(y, L)[::1]
    if len(H) > 600:
        H = H[np.linspace(0, len(H) - 1, 600).astype(int)]
    U, s, V = np.linalg.svd(H, full_matrices=False)
    V = V[:K].T
    z = np.linalg.eigvals(np.linalg.lstsq(V[:-1], V[1:], rcond=None)[0])
    p = np.log(z) * fs
    e = np.sqrt(np.convolve(np.abs(y) ** 2, np.ones(5) / 5, "same"))
    w = 1 / (e + noise * 1.5 + 0.003 * np.abs(y).max())
    if step > 1:
        y, t, w = y[::step], t[::step], w[::step]
    dmax = 60.0

    def unpack(q):
        return -np.exp(q[:K]) + 1j * q[K:]

    def solve(q):
        E = basis(unpack(q), t)
        a = np.linalg.lstsq(E * w[:, None], y * w, rcond=None)[0]
        return a, (E @ a - y) * w

    def res(q):
        r = solve(q)[1]
        return np.r_[r.real, r.imag]

    q0 = np.r_[np.log(np.clip(-p.real, dmin * 1.01, dmax * 0.99)), np.clip(p.imag, -60, 60)]
    if K > 1:
        for j in range(1, K):
            if abs(q0[j] - q0[0]) < 0.05 and abs(q0[K + j] - q0[K]) < 0.05:
                q0[j] += 0.3
    lo = np.r_[np.full(K, np.log(dmin)), np.full(K, -90.0)]
    hi = np.r_[np.full(K, np.log(dmax)), np.full(K, 90.0)]
    try:
        s = least_squares(
            res, q0, bounds=(lo, hi), x_scale=np.r_[np.full(K, 0.2), np.full(K, 1.0)], max_nfev=40
        )
    except Exception:
        return None
    a, r = solve(s.x)
    return unpack(s.x), a, np.sqrt((np.abs(r) ** 2).mean())


def analyse(x0, m, fmax=16000):
    """every partial of one note: number, Hz, [(rad/s, decay 1/s, level, phase)], fit error, level"""
    f0, B = f0B(x0, m)
    eps, tau = glide(x0, f0, B)
    x = dewarp(x0, eps, tau)
    f0, B = f0B(x, m)
    N = 1
    while N < len(x) + SR // 4:
        N *= 2
    X = np.fft.fft(x, N)
    out = []
    pk = np.abs(x).max()
    miss = 0
    for n in range(1, 200):
        fc = n * f0 * np.sqrt(1 + B * n * n)
        if fc > fmax:
            break
        bw = min(0.9 * f0, 240.0)
        c, fs, fr = band(X, N, fc, bw)
        T = len(x) / SR
        e = np.abs(c[: int(T * fs)])
        nz = np.sqrt((e[-max(4, int(0.25 * len(e))) :] ** 2).mean())
        t0 = max(1.3 / bw, 0.006)
        i0 = int(t0 * fs) + 1
        s = np.sqrt(np.convolve(e**2, np.ones(3) / 3, "same"))
        top = s[i0 : i0 + int(0.1 * fs) + 2].max()
        below = np.nonzero(s[i0:] < max(2 * nz, 1e-6 * pk))[0]
        t1 = min(T - 0.01, (i0 + (below[0] if len(below) else len(s) - i0 - 1)) / fs)
        if top < 3e-5 * pk or top < 3 * nz or t1 - t0 < 0.02:
            miss += 1
            if miss > 8:
                break
            continue
        miss = 0
        best = None
        for K in (1, 2, 3, 4):
            if K == 4 and (best is None or best[2] < 0.12):
                break
            g = fit_poles(c, fs, t0, t1, nz, K, dfloor(fr))
            if g is None:
                continue
            if np.abs(g[1]).max() > 6 * top:
                continue
            if K > 1 and any(abs(b) < 2.5 * nz and -q.real < 4 * dfloor(fr) for q, b in zip(g[0], g[1])):
                continue  # this pole copies the hiss, not the string
            if best is None or g[2] < best[2] * (0.85 if K == 2 else 0.8):
                best = g
        if best is None:
            continue
        p, a, err = best
        out.append(
            (n, fr, [(2 * np.pi * fr + q.imag, -q.real, abs(b), np.angle(b)) for q, b in zip(p, a)], err, top)
        )
    return f0, B, out, (eps, tau)


def synth(out, n, g=(0, 0.2)):
    t = np.arange(n) / SR
    tw = warp_t(t, *g)
    y = np.zeros(n)
    for _, _, P, _, _ in out:
        for w, d, a, ph in P:
            L = min(n, int(12 / d * SR))
            y[:L] += a * np.exp(-d * t[:L]) * np.cos(w * tw[:L] + ph)
    return y


def extras(r, n_max=44, floor_db=-68, pk=1.0):
    """modes left in the remainder: body, other strings, corrections of partials"""
    n = min(len(r), int(1.6 * SR))
    r = r[:n].copy()
    N = 1 << 17
    hz = SR / N
    w = np.zeros(n)
    a, b = int(0.03 * SR), min(n, int(0.55 * SR))
    w[a:b] = np.hanning(b - a)
    t = np.arange(n) / SR
    out = []
    bad = np.zeros(N // 2 + 1, bool)
    bad[: int(55 / hz)] = True
    bad[int(6000 / hz) :] = True
    fr_ax = np.fft.rfftfreq(N, 1 / SR)
    weight = np.minimum(fr_ax / 500, 1) ** 0.35
    for _ in range(n_max * 2):
        if len(out) >= n_max:
            break
        S = np.abs(np.fft.rfft((r * w)[:N], N)) * weight
        S[bad] = 0
        k = S.argmax()
        top = S[k] * 4 / (b - a)
        if 20 * np.log10(top / pk + 1e-12) < floor_db:
            break
        f = k * hz
        bad[max(0, k - int(4 / hz)) : k + int(4 / hz)] = True
        X = np.fft.fft(r, 1 << 18)
        c, fs, fr = band(X, 1 << 18, f, 44.0)
        T = n / SR
        e = np.abs(c[: int(T * fs)])
        nz = np.sqrt((e[int(0.75 * len(e)) :] ** 2).mean())
        i0 = int(0.028 * fs) + 1
        bel = np.nonzero(e[i0:] < 2 * nz)[0]
        t1 = min(T - 0.03, (i0 + (bel[0] if len(bel) else len(e) - i0 - 1)) / fs)
        g = None
        if t1 > 0.12:
            for K in (1, 2):
                h = fit_poles(c, fs, 0.028, t1, nz, K, dfloor(fr))
                if h is None or np.abs(h[1]).max() > 4 * e[i0:].max():
                    continue
                if g is None or h[2] < 0.8 * g[2]:
                    g = h
        if g is None or g[2] > 0.75:
            continue
        P = [(2 * np.pi * fr + q.imag, -q.real, abs(z), np.angle(z)) for q, z in zip(*g[:2])]
        m = np.zeros(n)
        for W, d, A, ph in P:
            m += A * np.exp(-d * t) * np.cos(W * t + ph)
        i, j = int(0.03 * SR), int(0.4 * SR)
        if ((r - m)[i:j] ** 2).sum() < (r[i:j] ** 2).sum() * 0.999:
            r -= m
            out.append((0, fr, P, g[2], top))
    return out
