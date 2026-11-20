#pragma once

// Дисплей і тач для прошивки етапу 5.
//  - lcd() повертає LovyanGFX-пристрій (ILI9488, SPI2, 480x320);
//  - readTouch() віддає вже відкалібровані координати в пікселях.

#include <Arduino.h>
#include <LovyanGFX.hpp>

namespace display {

void begin();

lgfx::LGFX_Device& lcd();

// true, якщо палець на екрані; x,y - координати в пікселях 480x320.
bool readTouch(int32_t* x, int32_t* y);

// Чи завантажено калібрування з NVS (інакше працює аварійне перетворення).
bool calibrated();

} // namespace display
