#pragma once

// Інтерфейс LVGL: чотири вкладки (Dashboard, Audio, Media, System),
// великі кнопки й товсті ползунки під керування пальцем.
// Задача UI працює на ядрі 1, оновлює віджети зі знімка AppState.

#include <Arduino.h>

namespace ui {

void begin();
void tick();
void taskThunk(void* arg);

} // namespace ui
