#include "Display.hpp"

#include "LGFX_Config.hpp"
#include "AppSerial.hpp"
#include "TouchCalibration.hpp"

namespace display {

namespace {

LGFX s_lcd;
touchcal::Affine s_affine;

// Аварійне перетворення, якщо в NVS немає калібрування:
// XPT2046 віддає 0..4095, вісь Y інвертована відносно екрана.
void rawToScreen(int32_t rawX, int32_t rawY, int32_t* outX, int32_t* outY)
{
    int32_t w = s_lcd.width();
    int32_t h = s_lcd.height();

    int32_t x = (int32_t)((int64_t)rawX * (w - 1) / 4095);
    int32_t y = (int32_t)((int64_t)(4095 - rawY) * (h - 1) / 4095);

    if (x < 0) x = 0;
    if (x > w - 1) x = w - 1;
    if (y < 0) y = 0;
    if (y > h - 1) y = h - 1;

    *outX = x;
    *outY = y;
}

} // namespace

void begin()
{
    s_lcd.init();
    s_lcd.setRotation(LGFX_ROTATION);
    s_lcd.setBrightness(255);

    if (!touchcal::load(&s_affine))
    {
        logLn("[UI] калібрування тача не знайдено, працює аварійне перетворення");
    }
    else
    {
        logLn("[UI] калібрування тача завантажено з NVS");
    }
}

lgfx::LGFX_Device& lcd()
{
    return s_lcd;
}

bool readTouch(int32_t* x, int32_t* y)
{
    lgfx::touch_point_t tp;
    memset(&tp, 0, sizeof(tp));

    if (s_lcd.getTouchRaw(&tp, 1) == 0)
    {
        return false;
    }

    if (s_affine.valid)
    {
        int32_t sx = 0;
        int32_t sy = 0;
        s_affine.mapRaw(tp.x, tp.y, &sx, &sy);

        int32_t w = s_lcd.width();
        int32_t h = s_lcd.height();
        if (sx < 0) sx = 0;
        if (sx > w - 1) sx = w - 1;
        if (sy < 0) sy = 0;
        if (sy > h - 1) sy = h - 1;

        *x = sx;
        *y = sy;
        return true;
    }

    rawToScreen(tp.x, tp.y, x, y);
    return true;
}

bool calibrated()
{
    return s_affine.valid;
}

} // namespace display
