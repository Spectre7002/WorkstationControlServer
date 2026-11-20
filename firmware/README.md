# Прошивка ESP32-S3 (PlatformIO / Arduino)

Етап 4 плану: перевірка залізного рівня до роботи над протоколом та екранами.

## Склад

| Шлях | Призначення |
| --- | --- |
| [`platformio.ini`](platformio.ini) | дві env: `display_test`, `touch_test` |
| [`boards/esp32-s3-devkitc-1-n16r8.json`](boards/esp32-s3-devkitc-1-n16r8.json) | board: 16 MB QIO flash, 8 MB OPI PSRAM (штатний board описує N8 без PSRAM) |
| [`include/lv_conf.h`](include/lv_conf.h) | конфіг LVGL 8.3 (увімкнений, порожній шаблон не працює) |
| [`include/LGFX_Config.hpp`](include/LGFX_Config.hpp) | ILI9488 на SPI2_HOST, XPT2046 на SPI3_HOST |
| [`include/AppSerial.hpp`](include/AppSerial.hpp) | `Serial` (USB CDC, логи) окремо від `Serial0` (UART0/CH340) |
| [`include/TouchCalibration.hpp`](include/TouchCalibration.hpp) | афінне перетворення тача, NVS `touchcal/cal` |
| [`src/display_test/main.cpp`](src/display_test/main.cpp) | скетч A: кольори, інверсія, смуги, градієнт, fps |
| [`src/touch_test/main.cpp`](src/touch_test/main.cpp) | скетч B: калібрування по 4 кутах, контроль похибки |

## Збірка

```powershell
py -m pip install --user platformio
cd firmware
py -m platformio run -e display_test
py -m platformio run -e touch_test
```

Обидві env перевірені: збірка проходить без помилок і без попереджень LVGL.

Прошивка (плата в режимі звичайного завантаження, порт CH340):

```powershell
py -m platformio run -e display_test -t upload
py -m platformio run -e touch_test -t upload
py -m platformio device monitor -b 115200
```

## Апаратні припущення

- Плата `esp32-s3-devkitc-1` N16R8, 16 MB flash, 8 MB octal PSRAM
  (`board_build.arduino.memory_type = qio_opi`).
- Дисплей ILI9488: SCLK 12, MOSI 11, MISO -1, CS 10, DC 8, RST 9, SPI2_HOST,
  запис 40 МГц. Логічний 480x320 отримано поворотом 1 (нативна панель 320x480).
- Тач XPT2046: CLK 16, MOSI 15, MISO 17, CS 18, INT 47, SPI3_HOST, 1 МГц,
  `bus_shared = false`.
- GPIO 35-37 зайняті octal PSRAM і не використовуються.
- Підсвітка на 3.3 V, тому `setBrightness` не має апаратного ефекту.

## Що перевіряти

### Скетч A (`display_test`)

1. Заливка червоним, зеленим, синім, білим, чорним.
   - Червоний і синій переплутані -> `cfg.rgb_order = true` у `LGFX_Config.hpp`.
   - Чорний показується білим (усе інвертоване) -> `cfg.invert = true`.
2. Смуги R G B Y C M W K - порядок кольорів (червоний ліворуч).
3. Сірий градієнт - рівність без сходинок і відтінків.
4. Крок `INVERT` вмикає інверсію і вимикає її назад, потім іде бенчмарк.
5. Бенчмарк: fps повної заливки 480x320 при 40 МГц. ILI9488 по SPI працює
   в 18-бітному режимі (3 байти на піксель, 460800 байт на кадр), тому
   орієнтир - приблизно 8-12 fps. Артефакти -> перезібрати з
   `-DLGFX_FREQ_WRITE=27000000` у `build_flags`.
6. У лог старту виводиться розмір PSRAM. Очікується близько 8 MB;
   `PSRAM: НЕ ЗНАЙДЕНО` означає проблему з `memory_type` або board-файлом.

### Скетч B (`touch_test`)

1. Перший запуск: калібрування по 4 кутах, далі контрольний прохід.
2. Критерій приймання: максимальна похибка <= 5 px (лог і екран).
3. Перезавантаження: калібрування береться з NVS, одразу робочий режим.
4. Довге натискання 3 с у лівому верхньому куті - скидання калібрування.
5. Якщо похибка більша за 5 px, скетч сам перезапускає калібрування.

Перевірка портів: `Serial` (USB CDC) показує логи, `Serial0` (UART0, CH340)
отримує один рядок `{"boot":"..."}` на старті та `{"hb":N}` раз на 5 с.
Це підтверджує, що UART0/CH340 живий і готовий до протоколу етапу 5.

## Перевірка без заліза

Математика калібрування перевірена окремо на синтетичній моделі XPT2046
(сирі 200..3800, інверсія осі Y, перекіс): похибка в кутах і всередині екрана
0.000 px, вироджений випадок відсіюється.

```powershell
py tools/check_touch_fit.py
```

## Відомі обмеження

- Етап 4 не містить протоколу і UI: лише перевірка заліза.
- Написи на екрані латиницею: вбудований шрифт LovyanGFX містить лише ASCII.
  Кирилиця буде на етапі 5 з власним шрифтом `lv_font_conv`.
- LVGL і ArduinoJson уже в `lib_deps` для етапу 5, але скетчі етапу 4 їх не
  використовують.
- `cfg.invert` і `cfg.rgb_order` виставлені в `false`; фактичні значення
  визначаються за результатами скетча A і фіксуються перед етапом 5.
