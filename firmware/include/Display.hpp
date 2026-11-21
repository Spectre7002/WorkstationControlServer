#pragma once

// Дисплей і тач для прошивки.
//  - lcd() повертає LovyanGFX-пристрій (ILI9488, SPI2, 480x320);
//  - readTouch() віддає вже відкалібровані координати в пікселях;
//  - writePixelsLvgl() конвертує буфер LVGL (RGB565) у формат панелі.

#include <Arduino.h>
#include <LovyanGFX.hpp>
#include <lvgl.h>

namespace display {

void begin();

lgfx::LGFX_Device& lcd();

// true, якщо палець на екрані; x,y - координати в пікселях 480x320.
bool readTouch(int32_t* x, int32_t* y);

// Чи завантажено калібрування з NVS (інакше працює аварійне перетворення).
bool calibrated();

// Відправляє пікселі LVGL на панель з явною конвертацією RGB565 -> RGB888.
// Використовувати ЛИШЕ всередині startWrite()/endWrite().
void writePixelsLvgl(const lv_color_t* color, size_t count);

} // namespace display
