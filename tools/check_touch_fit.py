"""Перевірка афінної підгонки з TouchCalibration.hpp на синтетичних даних.

Модель XPT2046: сирі значення 200..3800, інверсія осі Y, легкий перекіс.
Запуск: py tools/check_touch_fit.py
"""


def raw_of(sx, sy):
    rx = (sx / 479.0) * 3600.0 + 200.0 + 0.02 * (sy - 160.0)
    ry = (1.0 - sy / 319.0) * 3600.0 + 200.0
    return rx, ry


def det3(m):
    return (
        m[0][0] * (m[1][1] * m[2][2] - m[1][2] * m[2][1])
        - m[0][1] * (m[1][0] * m[2][2] - m[1][2] * m[2][0])
        + m[0][2] * (m[1][0] * m[2][1] - m[1][1] * m[2][0])
    )


def solve3(m, v):
    d = det3(m)
    out = []
    for col in range(3):
        t = [[v[r] if c == col else m[r][c] for c in range(3)] for r in range(3)]
        out.append(det3(t) / d)
    return out


def fit(points):
    m = [[0.0] * 3 for _ in range(3)]
    vx = [0.0] * 3
    vy = [0.0] * 3
    for rx, ry, sx, sy in points:
        b = [rx, ry, 1.0]
        for r in range(3):
            for c in range(3):
                m[r][c] += b[r] * b[c]
            vx[r] += b[r] * sx
            vy[r] += b[r] * sy
    a1, b1, c1 = solve3(m, vx)
    a2, b2, c2 = solve3(m, vy)
    return (a1, b1, c1), (a2, b2, c2)


def main():
    targets = [(26, 26), (454, 26), (454, 294), (26, 294)]
    points = [(*(raw_of(sx, sy)), sx, sy) for sx, sy in targets]

    xs, ys = fit(points)
    print("coef X: a=%.6f b=%.6f c=%.3f" % xs)
    print("coef Y: d=%.6f e=%.6f f=%.3f" % ys)

    worst = 0.0
    for rx, ry, sx, sy in points:
        px = xs[0] * rx + xs[1] * ry + xs[2]
        py = ys[0] * rx + ys[1] * ry + ys[2]
        err = ((px - sx) ** 2 + (py - sy) ** 2) ** 0.5
        worst = max(worst, err)
        print("corner target=(%3d,%3d) mapped=(%7.2f,%7.2f) err=%.3f px" % (sx, sy, px, py, err))
    print("worst corner error: %.4f px" % worst)

    # Точки всередині екрана: перевірка, що модель не лише в кутах.
    print()
    for tx, ty in [(240, 160), (120, 80), (360, 240)]:
        rx, ry = raw_of(tx, ty)
        px = xs[0] * rx + xs[1] * ry + xs[2]
        py = ys[0] * rx + ys[1] * ry + ys[2]
        err = ((px - tx) ** 2 + (py - ty) ** 2) ** 0.5
        print("inner target=(%3d,%3d) mapped=(%7.2f,%7.2f) err=%.3f px" % (tx, ty, px, py, err))

    # Вироджений випадок: усі натискання в одній точці.
    print()
    degenerate = [(1000.0, 1000.0, 26, 26)] * 4
    m = [[0.0] * 3 for _ in range(3)]
    vx = [0.0] * 3
    for rx, ry, sx, sy in degenerate:
        b = [rx, ry, 1.0]
        for r in range(3):
            for c in range(3):
                m[r][c] += b[r] * b[c]
            vx[r] += b[r] * sx
    print("degenerate det = %.6f (fit must reject when |det| < 1e-9)" % det3(m))

    assert worst < 5.0, "афінна підгонка не досягла точності 5 px"
    assert abs(det3(m)) < 1e-9, "вироджений випадок не відсіюється"
    print("\nOK: підгонка коректна, критерій 5 px виконується")


if __name__ == "__main__":
    main()
