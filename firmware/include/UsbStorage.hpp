#pragma once

#include <stddef.h>
#include <stdint.h>

namespace usbStorage
{
// Готує розділ ffat (FFat.begin -> запис/перевірка Download_WorkstationControlServer.bat -> FFat.end)
// та ініціалізує USBMSC поверх wear-levelling шару розділу ffat.
// Має викликатися ДО USB.begin().
bool begin();

bool isReady();
uint32_t blockCount();
uint16_t blockSize();
} // namespace usbStorage
