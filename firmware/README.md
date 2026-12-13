# Прошивка ESP32-S3 (PlatformIO / Arduino)

Етапи 4 і 5: перевірка заліза, протокол з ПК і LVGL-інтерфейс.

## Склад

| Шлях | Призначення |
| --- | --- |
| [`platformio.ini`](platformio.ini) | три env: `display_test`, `touch_test`, `app` |
| [`boards/esp32-s3-devkitc-1-n16r8.json`](boards/esp32-s3-devkitc-1-n16r8.json) | board: 16 MB QIO flash, 8 MB OPI PSRAM (штатний board описує N8 без PSRAM) |
| [`include/lv_conf.h`](include/lv_conf.h) | конфіг LVGL 8.3: пул 192 KB у PSRAM, власні шрифти |
| [`include/LGFX_Config.hpp`](include/LGFX_Config.hpp) | ILI9488 на SPI2_HOST, XPT2046 на SPI3_HOST |
| [`include/AppSerial.hpp`](include/AppSerial.hpp) | `ProtoSerial` (TinyUSB CDC `USBSerial` + UART0 `Serial`), потокобезпечні логи |
| [`include/TouchCalibration.hpp`](include/TouchCalibration.hpp) | афінне перетворення тача, NVS `touchcal/cal`, порог 25 px |
| [`include/AppState.hpp`](include/AppState.hpp) | спільний стан під мʼютексом (знімок для UI) |
| [`include/SerialLink.hpp`](include/SerialLink.hpp) | протокол: задача rx (ядро 0) і tx з троттлінгом (ядро 1) |
| [`include/Display.hpp`](include/Display.hpp) | дисплей і відкалібрований тач |
| [`include/Ui.hpp`](include/Ui.hpp) | LVGL-інтерфейс |
| [`src/app/`](src/app/) | реалізація AppState, SerialLink, Display, Ui |
| [`src/main_app/main.cpp`](src/main_app/main.cpp) | прошивка: ініціалізація, WDT, моніторинг памʼяті |
| [`src/ui/lv_font_ui_*.c`](src/ui/) | шрифти 14/20/28 з кирилицею (Verdana, bpp 4) |
| [`src/display_test/main.cpp`](src/display_test/main.cpp) | скетч A (етап 4): кольори, інверсія, fps |
| [`src/touch_test/main.cpp`](src/touch_test/main.cpp) | скетч B (етап 4): калібрування тача |

## Збірка

```powershell
py -m pip install --user platformio
cd firmware
py -m platformio run -e app
```

Перевірені env: `app`, `display_test`, `touch_test` — усі збираються без помилок
і без попереджень. Прошивка `app`: RAM 16.9 %, Flash 9.5 %.

```powershell
py -m platformio run -e app -t upload
py -m platformio device monitor -b 115200
```

Шрифти згенеровані `lv_font_conv` з `C:\Windows\Fonts\verdana.ttf`:

```powershell
npx lv_font_conv --font verdana.ttf -r "0x20-0x7F,0x400-0x4FF,0x2013-0x2014,0x2022,0x00B0,0x2116" `
  --size 20 --bpp 4 --format lvgl --lv-include lvgl.h --lv-font-name lv_font_ui_20 -o src/ui/lv_font_ui_20.c
```

## Архітектура прошивки

- Ядро 0: `proto_rx` читає `USBSerial` (TinyUSB CDC на USB-OTG) і `Serial`
  (UART0/CH340, 921600 бод), збирає рядки по `\n` (ліміт 2048 байт), розбирає
  ArduinoJson і пише в `AppState` під мʼютексом. Відповіді йдуть в обидва порти
  одночасно, тому плата працює і з прямим USB-кабелем, і через CH340.
- Ядро 1: `proto_tx` відправляє команди з черги; гучність троттлиться до 50 мс
  і зберігає лише останнє значення. `ui` крутить `lv_timer_handler` кожні 5 мс.
- Arduino `loop()` лишається службовим: моніторинг памʼяті раз на 10 с.
- Watchdog (30 с) стоїть на UI-задачі: якщо LVGL зависне, плата перезавантажиться.
- LVGL: подвійний буфер 480x40 у внутрішній DMA-RAM, пул LVGL (192 KB) у PSRAM
  через `LV_MEM_POOL_ALLOC ps_malloc`.

### Колір і ILI9488 на SPI

`Panel_ILI9488` по SPI працює **лише** в 18-бітному режимі: у
`Panel_ILI948x::setColorDepth_impl` будь-яка глибина при `bus_spi`
перетворюється на `rgb888_3Byte`, тому `setColorDepth(16)` не допомагає.
Додатково `pixelcopy_t` виставляє `no_convert = (src_depth == dst_depth)`
(`pixelcopy.inl:44`). Якщо віддати LVGL-буфер як `uint16_t*` або `rgb565_t*`,
глибини збігаються і сирі 16-бітні байти йдуть у 18-бітну панель: чорний стає
синім, білий текст зникає.

Тому [`Display.cpp`](src/app/Display.cpp) конвертує RGB565 у 3 байти R,G,B
блоками по 480x16 px і віддає їх як `lgfx::bgr888_t*`. Конверсія детермінована
і не залежить від того, яку глибину вибрав драйвер.

`cfg.invert` винесено у макрос `LGFX_INVERT`. **Усі три env збираються з
`LGFX_INVERT=0`**: на цьому екземплярі матриці інверсія не потрібна. З
`LGFX_INVERT=1` чорний фон ставав білим, а голуба активна вкладка - оранжевою.

### Тики LVGL

`LV_TICK_CUSTOM` у конфігу `0`, тому LVGL **не** бере час самостійно: потрібен
явний виклик `lv_tick_inc(delta)` перед `lv_timer_handler()`. Без нього
таймери не спрацьовують і жодне натискання не обробляється - кнопки "мертві",
хоча сам тач і калібрування працюють. Виклик є в [`Ui.cpp`](src/app/Ui.cpp)
`tick()`.

### Шрифти

Шрифти `lv_font_ui_14/20/28` згенеровані зі стисненням
(`bitmap_format = LV_FONT_FMT_TXT_COMPRESSED`, значення 1). Для них
обов'язковий `LV_USE_FONT_COMPRESSED 1` у [`lv_conf.h`](include/lv_conf.h):
без цього прапорця LVGL лише пише попередження в лог і **не малює жодного
глифа** - текст відсутній повністю.

## Інтерфейс

Розміри підібрані під палець, а не під мишу.

| Елемент | Розмір |
| --- | --- |
| Кнопки вкладок | 120x46 |
| Кнопки дій System | 228x62 |
| Mute / Mic Mute | 230x58 |
| Кнопки медіа | 149x72 |
| Ползунок (майстер, яскравість, програми) | смуга 26 px, повзунок ~44 px |

Екрани:

1. **ОГЛЯД** — CPU/GPU/RAM (смуга + відсоток, температура, частота) і панель
   мережі (процес, IP, ping, країна, швидкості). Для `gpu.est = 1` підпис `iGPU`.
2. **ЗВУК** — майстер-ползунок, Mute, Mic Mute, прокручуваний список програм
   (імʼя, ползунок, кнопка M).
3. **МЕДІА** — назва, виконавець, стан і три великі кнопки.
4. **СИСТЕМА** — блокування, вимкнення екрана, сон і вимкнення (останні два
   через вікно підтвердження), ползунок яскравості.

Статусна строка: `PC ONLINE/OFFLINE`, профіль, лічильники `tx/rx`.
При втраті звʼязку (3 с тишини) показується оверлей `PC OFFLINE`, UI живий.

## Захист від відлуння

- ESP ігнорує вхідні `vol`/`apps` протягом 700 мс після власної зміни
  (поки палець на ползунку і трохи потому).
- ПК надсилає `vol` не частіше 20 разів на секунду (`DeviceBridge`), ESP — не
  частіше 50 мс і лише останнє значення.

## Апаратні припущення

- Плата `esp32-s3-devkitc-1` N16R8, 16 MB flash, 8 MB octal PSRAM.
- Дисплей ILI9488: SCLK 12, MOSI 11, MISO -1, CS 10, DC 8, RST 9, SPI2, 40 МГц,
  поворот 1 (480x320). На перевіреному екземплярі `rgb_order = false`,
  `invert = false`, артефактів на 40 МГц немає.
- Тач XPT2046: CLK 16, MOSI 15, MISO 17, CS 18, INT 47, SPI3, 1 МГц,
  `bus_shared = false`.
- GPIO 35-37 зайняті octal PSRAM і не використовуються.
- Підсвітка на 3.3 V, тому `setBrightness` не має апаратного ефекту;
  яскравість у вкладці «Система» керує яскравістю монітора ПК.

## Перевірка без заліза

```powershell
py tools/check_touch_fit.py      # афінна підгонка калібрування
py tools/check_proto_parity.py   # рядки прошивки проти Protocol.cs
```

`check_proto_parity.py` повторює правила `TryParseCommand`: усі 24 рядки
прошивки проходять, 6 негативних випадків відсіюються.

## Що перевіряти на залізі

1. `app` стартує, у лог іде розмір PSRAM близько 8 MB і вільна внутрішня RAM.
2. Вкладки перемикаються пальцем, кнопки натискаються без промахів.
3. Ползунок гучності рухає звук на ПК і не смикається від відлуння.
4. Mute/Mic Mute, кнопки медіа, блокування й вимкнення екрана працюють.
5. Сон і вимкнення питають підтвердження (на ПК потрібен `allowPowerCommands`).
6. Витягнути кабель: за 3 с зʼявляється `PC OFFLINE`, UI живий; після
   повернення кабелю стан відновлюється сам.
7. 30 хвилин роботи: `[MEM]` у лог не показує спаду `heap`/`psram`.

## Відомі обмеження

- Обкладинки треків, автопрофіль і трей — етап 6.
- Сон і вимкнення виконуються лише при `allowPowerCommands = true` на ПК,
  інакше ПК відповідає `err` (текст видно в лог).
- Якщо тач не калібрований (немає запису в NVS), працює наближене
  перетворення; для точного — прогнати `touch_test`.
