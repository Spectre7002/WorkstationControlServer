#pragma once

// Інтерфейс LVGL: три вкладки (Монитор, Тести, Сеанс),
// великі кнопки й товсті ползунки під керування пальцем.
// Задача UI працює на ядрі 1, оновлює віджети зі знімка AppState.

#include <Arduino.h>

namespace ui {

void begin();
void tick();
void taskThunk(void* arg);

} // namespace ui
