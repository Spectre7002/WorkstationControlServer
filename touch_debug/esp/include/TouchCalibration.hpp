#pragma once

// Афінне перетворення "сирі значення тача -> пікселі екрана" з калібруванням
// по чотирьох кутах і збереженням у NVS (Preferences).
// Використовується скетчем touch_test (етап 4) і прошивкою (етап 5).
//
// Порог точності - 25 px: інтерфейс керується пальцем, тому надмірна
// точність не потрібна, а помилкові відмови калібрування дратують.

#include <Arduino.h>
#include <Preferences.h>
#include <math.h>
#include <string.h>

namespace touchcal {

static constexpr const char* NVS_NAMESPACE = "touchcal";
static constexpr uint32_t    NVS_MAGIC     = 0x54434C31; // "TCL1"
static constexpr uint8_t     MAX_POINTS    = 4;

// x_screen = a * x_raw + b * y_raw + c
// y_screen = d * x_raw + e * y_raw + f
struct Affine
{
    float   a = 0.0f;
    float   b = 0.0f;
    float   c = 0.0f;
    float   d = 0.0f;
    float   e = 0.0f;
    float   f = 0.0f;
    bool    valid = false;
    uint8_t points = 0;

    void mapRaw(int32_t rawX, int32_t rawY, int32_t* outX, int32_t* outY) const
    {
        *outX = (int32_t)lroundf(a * (float)rawX + b * (float)rawY + c);
        *outY = (int32_t)lroundf(d * (float)rawX + e * (float)rawY + f);
    }
};

struct RawPoint
{
    int32_t rawX;
    int32_t rawY;
    int32_t screenX;
    int32_t screenY;
};

// Рішення системи 3x3 методом Крамера. Повертає false для виродженої матриці.
inline bool solve3x3(const double m[3][3], const double v[3], double out[3])
{
    double det = m[0][0] * (m[1][1] * m[2][2] - m[1][2] * m[2][1])
               - m[0][1] * (m[1][0] * m[2][2] - m[1][2] * m[2][0])
               + m[0][2] * (m[1][0] * m[2][1] - m[1][1] * m[2][0]);

    if (fabs(det) < 1e-9)
    {
        return false;
    }

    for (int col = 0; col < 3; ++col)
    {
        double t[3][3];
        for (int r = 0; r < 3; ++r)
        {
            for (int c = 0; c < 3; ++c)
            {
                t[r][c] = (c == col) ? v[r] : m[r][c];
            }
        }
        double d = t[0][0] * (t[1][1] * t[2][2] - t[1][2] * t[2][1])
                 - t[0][1] * (t[1][0] * t[2][2] - t[1][2] * t[2][0])
                 + t[0][2] * (t[1][0] * t[2][1] - t[1][1] * t[2][0]);
        out[col] = d / det;
    }

    return true;
}

// МНК-підгонка афінних коефіцієнтів за 3..4 точками (нормальні рівняння).
inline bool fit(const RawPoint* pts, uint8_t count, Affine* out)
{
    if (count < 3 || out == nullptr)
    {
        return false;
    }

    double m[3][3] = { {0, 0, 0}, {0, 0, 0}, {0, 0, 0} };
    double vx[3]   = {0, 0, 0};
    double vy[3]   = {0, 0, 0};

    for (uint8_t i = 0; i < count; ++i)
    {
        const double basis[3] = { (double)pts[i].rawX, (double)pts[i].rawY, 1.0 };
        for (int r = 0; r < 3; ++r)
        {
            for (int c = 0; c < 3; ++c)
            {
                m[r][c] += basis[r] * basis[c];
            }
            vx[r] += basis[r] * (double)pts[i].screenX;
            vy[r] += basis[r] * (double)pts[i].screenY;
        }
    }

    double sx[3];
    double sy[3];
    if (!solve3x3(m, vx, sx) || !solve3x3(m, vy, sy))
    {
        return false;
    }

    out->a = (float)sx[0];
    out->b = (float)sx[1];
    out->c = (float)sx[2];
    out->d = (float)sy[0];
    out->e = (float)sy[1];
    out->f = (float)sy[2];
    out->points = count;
    out->valid = true;

    // Санітарна перевірка: масштаб має бути додатним і розумним.
    float scaleX = fabsf(out->a) + fabsf(out->b);
    float scaleY = fabsf(out->d) + fabsf(out->e);
    if (scaleX < 1e-6f || scaleY < 1e-6f || scaleX > 10.0f || scaleY > 10.0f)
    {
        out->valid = false;
        return false;
    }

    return true;
}

struct StoredBlob
{
    uint32_t magic;
    Affine   affine;
    RawPoint points[MAX_POINTS];
    uint8_t  count;
    uint8_t  reserved[3];
};

inline bool load(Affine* out)
{
    Preferences prefs;
    if (!prefs.begin(NVS_NAMESPACE, true))
    {
        return false;
    }

    StoredBlob blob;
    size_t got = prefs.getBytes("cal", &blob, sizeof(blob));
    prefs.end();

    if (got != sizeof(blob) || blob.magic != NVS_MAGIC || !blob.affine.valid)
    {
        return false;
    }

    *out = blob.affine;
    return true;
}

inline bool save(const Affine& affine, const RawPoint* pts, uint8_t count)
{
    StoredBlob blob;
    memset(&blob, 0, sizeof(blob));
    blob.magic   = NVS_MAGIC;
    blob.affine  = affine;
    blob.count   = (count > MAX_POINTS) ? MAX_POINTS : count;
    for (uint8_t i = 0; i < blob.count; ++i)
    {
        blob.points[i] = pts[i];
    }

    Preferences prefs;
    if (!prefs.begin(NVS_NAMESPACE, false))
    {
        return false;
    }
    size_t written = prefs.putBytes("cal", &blob, sizeof(blob));
    prefs.end();
    return written == sizeof(blob);
}

inline void clear()
{
    Preferences prefs;
    if (prefs.begin(NVS_NAMESPACE, false))
    {
        prefs.remove("cal");
        prefs.end();
    }
}

} // namespace touchcal
