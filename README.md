<div align="center">
  <img src="src/FluxCord/Assets/fluxcord.svg" width="128" height="128" alt="FluxCord Logo" />
  <h1>FluxCord</h1>
  <p><b>Ультрабыстрый нативный клиент Discord для Windows без Electron и Chromium</b></p>
  <p>
    <a href="https://so2k.github.io/FluxCord/"><img src="https://img.shields.io/badge/Website-so2k.github.io%2FFluxCord-5865F2?style=for-the-badge" alt="Website" /></a>
    <a href="https://github.com/So2K/FluxCord/releases/latest/download/FluxCord-Setup.exe"><img src="https://img.shields.io/github/v/release/So2K/FluxCord?label=Installer&color=23A55A&style=for-the-badge" alt="Download Installer" /></a>
    <img src="https://img.shields.io/badge/Windows-x64%20NativeAOT-23A55A?style=for-the-badge" alt="Windows x64" />
    <img src="https://img.shields.io/badge/RAM-14--25%20MB-00B0F4?style=for-the-badge" alt="RAM 14-25MB" />
    <img src="https://img.shields.io/badge/DAVE%20E2EE-libdave%201.3.0-8B5CF6?style=for-the-badge" alt="DAVE E2EE" />
  </p>
</div>

---

**Стек:** `.NET 10 NativeAOT` + `Win32` + `Direct2D 1.1 (DXGI FlipDiscard)` + C++20 `AVX2` Zero-Copy медиа-движок (`DXGI Desktop Duplication` + `WGC Window Capture` → `NV12 VRAM` → `NVENC / NVDEC`) + `WASAPI Pro Audio` + официальный `discord/libdave v1.3.0` (MLS E2EE).

## Скачать
🌐 **Сайт загрузки:** **[so2k.github.io/FluxCord](https://so2k.github.io/FluxCord/)**

- **🚀 Установщик Windows (рекомендуется, ~7.9 МБ):** **[FluxCord-Setup.exe](https://github.com/So2K/FluxCord/releases/latest/download/FluxCord-Setup.exe)** — ставится за 2 секунды без прав администратора (`%LOCALAPPDATA%\Programs\FluxCord`), создаёт ярлыки на Рабочем столе и в меню «Пуск», прописывается в «Приложения и возможности» и сразу запускает клиент.
- **📦 Portable-архив (без установки, ~7.5 МБ):** **[FluxCord Releases (ZIP)](https://github.com/So2K/FluxCord/releases/latest)** — распакуй в любую папку и запускай `FluxCord.exe`.

Все последующие обновления прилетят прямо внутрь клиента с **автоматическим возвратом в голосовой канал и открытые стримы**.

## Ключевые цифры (реальные замеры `v1.1.9+`)
- **Память (Zero-Idle Hyper-Diet):** **14.2 МБ RAM** в трее / **25.6 МБ RAM** с открытым окном (`~117 МБ` при одновременном просмотре 2 стримов `1080p60 + 1440p30` + исходящем стриме + голосе)
- **CPU / GPU в простое:** **0.00% CPU / 0.0% GPU** в трее (`~0.09% CPU` с открытым окном, `EcoQoS` + GPU Stage Cache)
- **Захват окон и экранов (Zero-Copy GPU):** `Windows.Graphics.Capture` (WGC) для отдельных окон + `DXGI Desktop Duplication` для экранов, **0.23 мс** кодирование `RTX NVENC` (`1440p / 4K 60–120 FPS`, `H.264 / HEVC / AV1`)
- **Декодирование входящих стримов (NVDEC):** **0.2–0.4 мс**, до **4 стримов одновременно** в сетке + мгновенный фокус на весь экран
- **Размер дистрибутива:** ~**7.9 МБ** установщик / ~**7.5 МБ** portable, запуск за `<0.4 сек`

## Возможности
- **⚡ Стрим 2 экранов сразу (Dual-Screen 32:9 Zero-Copy GPU):** аппаратный захват **Монитора 1 + Монитора 2 одновременно** прямо в VRAM через два `IDXGIOutputDuplication` → композитинг на GPU (`ID3D11VideoProcessor`, `3840×1080` или `2560×720`) → `NVENC` (**0.18 мс/кадр**, 0% CPU копирования) прямо в Discord Go Live.
- **Ультра-обновления с возвратом в звонок:** фоновая предзагрузка обновлений с GitHub Releases, проверка SHA-256, атомарная замена за `<1 сек` с откатом при сбое и **автоматический возврат в тот же голосовой канал, с тем же мьютом/деафеном, открытыми стримами друзей (и их громкостью) и запущенной трансляцией экрана**.
- **Голос и шумоподавление Pro Audio:** WASAPI Event-Driven + Opus Stereo 128 кбит/с + адаптивный 20 мс джиттер-буфер + 6 режимов шумоподавления (`Auto Best`, `DeepFilter/MMSE-LSA + KeyKill`, `NVIDIA Broadcast AFX`, `RNNoise`, `Studio DSP`, `Off`) + настройка громкости каждого участника и стрима (`0–200%`).
- **Звук демки без эха:** захват системного/игрового звука через **Windows Process Loopback** (исключает сам процесс FluxCord — друзья слышат игру/браузер, но не эхо своих голосов) с автоматическим fallback на WASAPI Loopback.
- **Турбо-сеть и выбор серверов RTC:** Windows `qWAVE` QoS + `DSCP EF46` (голос) / `AF41` (видео), таймер `1 мс`, `MMCSS Pro Audio / Games`, живой график пинга, параллельный замер регионов RTC и переключение сервера в 1 клик.
- **Полный интерфейс Discord:** вход по QR-коду или токену (шифруется Windows DPAPI), `Ctrl+K` живой поиск, `Ctrl+F` поиск по каналу, список участников, друзья и ЛС, карточки профилей, Drag & Drop + `Ctrl+V` загрузка скриншотов, Lightbox, редактирование сообщений, реакции, эмодзи, закреплённые сообщения, звуки интерфейса и перенос настроек из Dorion/Discord.

## Горячие клавиши
| Комбинация | Действие |
|---|---|
| `Ctrl + K` | Быстрый переход (живой поиск по серверам, каналам и ЛС) |
| `Ctrl + F` | Поиск сообщений в текущем канале |
| `Ctrl + Shift + M` | Вкл/выкл микрофон |
| `Ctrl + Shift + D` | Вкл/выкл звук (Deafen) |
| `Alt + ↑ / ↓` | Предыдущий / следующий текстовый канал |
| `Ctrl + V` | Мгновенная отправка скриншота из буфера обмена |
| `Esc` | Закрыть оверлей / выйти из фокуса стрима |

## Сборка из исходников (Windows x64)
Требуется: Visual Studio 2022/2026 (C++20 + CMake + Ninja) и `.NET 10 SDK`.
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\release.ps1 -Version 1.0.0 -SkipUpload
```
