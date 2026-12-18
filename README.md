# Telegram Sticker Bot

Бот на **C# / .NET 10**, создающий настоящие статические и видеостикеры из присланных медиа. Нейросети выполняются локально на NVIDIA GPU в отдельном Python-процессе. Сторонних API удаления фона нет.

Проект рассчитан прежде всего на RTX 4070 Ti 12 ГБ, одного владельца или небольшую группу разрешённых пользователей.

> Статус: подготовлен исходный код MVP и проверен конвейер Pillow/FFmpeg с тестовыми масками. В окружении разработки не было .NET SDK, CUDA, весов моделей и токена Telegram — компиляция C#, работа моделей, реальные сроки и отправка через Telegram ещё требуют проверки на целевой машине.

## Возможности

- Фото Telegram и файлы JPG, PNG, WEBP, BMP → WEBP со стороной 512 px, альфа-каналом, до 512 000 байт.
- Видео, GIF, видеосообщения → WEBM (VP9 + alpha), 512×512, максимум 3 секунды, без звука, до 256 000 байт. При необходимости качество и FPS понижаются.
- BiRefNet General автоматически выбирает главный объект.
- Для видео только первый кадр проходит через BiRefNet, затем MatAnyone распространяет его маску во времени, используя свою память. Общая рамка и положение объекта фиксированы на протяжении ролика.
- Белая обводка (3 px по умолчанию), сохранение пропорций и прозрачные края.
- Long polling без webhook, HTTPS-сервера или публичного порта.
- Один GPU-запрос одновременно, очередь до 8 ожидающих файлов, один активный запрос на пользователя.
- Временные файлы удаляются после обработки. Список разрешённых ID защищает GPU от случайного использования.

Бот отправляет результат методом Telegram Bot API `sendSticker`. Стикерпак автоматически не создаётся; полученный стикер можно сохранить/переслать или добавить в набор средствами Telegram.

## Архитектура

```text
Telegram ── Bot API ── bot/StickerBot.csproj (C#)
                            │ HTTPS Telegram, HTTP localhost
                            ▼
                      worker/app.py (FastAPI)
                       ├─ Фото: BiRefNet
                       ├─ Видео: первый кадр BiRefNet → MatAnyone
                       └─ Общий кроп → RGBA → WEBP / VP9 + alpha
```

Движок PyTorch используется только для ML; логика бота, очереди, работы с Telegram и сетевого обмена написана на C#. Веса загружаются один раз при старте GPU-сервиса и остаются в видеопамяти; у каждого видео независимое временное состояние MatAnyone.

## 1. Предварительные требования

- Windows 10/11 c драйвером NVIDIA (предпочтительно WSL2 для Python-части) либо Linux x86_64.
- Python **3.10**, Git, FFmpeg с энкодером `libvpx-vp9`, ffprobe.
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- Интернет для первичной установки библиотек, скачивания весов и обмена с Telegram. После кеширования весов нейросети не отправляют изображения во внешние сервисы. Telegram сам получает передаваемые ему медиа.
- Несколько гигабайт свободного места для Python, CUDA-колёс и весов. GPU-драйвер должен поддерживать CUDA 12.4. Отдельный CUDA Toolkit не нужен для официальных колёс PyTorch.

Проверки:

```bash
nvidia-smi
dotnet --version
ffmpeg -encoders
ffprobe -version
```

В списке энкодеров FFmpeg должен быть `libvpx-vp9`.

## 2. Установка GPU-сервиса — рекомендуемый способ (Linux / WSL2)

На Windows можно использовать [WSL2](https://learn.microsoft.com/windows/wsl/install) с Ubuntu 22.04 и драйвером NVIDIA для WSL. Не устанавливайте Linux-драйвер NVIDIA внутри WSL; используется Windows-драйвер. В Ubuntu откройте папку распакованного проекта.

```bash
sudo apt update
sudo apt install -y python3.10 python3.10-venv python3.10-dev git build-essential ffmpeg libgl1 libglib2.0-0
bash scripts/install-worker.sh
bash scripts/start-worker.sh
```

Первый запуск загружает BiRefNet и MatAnyone из Hugging Face и прогревает модель фото. Он может занять несколько минут. Дождитесь сообщения `GPU ready` и `Uvicorn running on http://127.0.0.1:8765`.

Проверка из другого терминала:

```bash
curl http://127.0.0.1:8765/health
```

Ожидаемый ответ: `{"ready":true,"busy":false,"video_fps":20}`.

### Вариант установки непосредственно в Windows (PowerShell)

Для нативного Windows потребуются Python 3.10, Git и FFmpeg в PATH. Зависимости MatAnyone включают пакеты с нативными расширениями; если pip не находит подходящих колёс, может потребоваться Visual C++ Build Tools, либо проще использовать описанный выше WSL2.

```powershell
py -3.10 -m venv .venv
.\.venv\Scripts\python.exe -m pip install --upgrade pip setuptools wheel
.\.venv\Scripts\python.exe -m pip install torch==2.6.0 torchvision==0.21.0 --index-url https://download.pytorch.org/whl/cu124
.\.venv\Scripts\python.exe -m pip install --prefer-binary -r worker\requirements.txt
.\.venv\Scripts\python.exe -m pip check
.\.venv\Scripts\python.exe -c "import torch; assert torch.cuda.is_available(); print(torch.cuda.get_device_name(0))"
.\.venv\Scripts\python.exe -m uvicorn app:app --app-dir worker --host 127.0.0.1 --port 8765 --workers 1
```

> Модель BiRefNet использует собственную реализацию через `trust_remote_code=True`. Загружайте только официальный репозиторий. При ревью зависимостей рекомендуется зафиксировать проверенные ревизии (переменная BIREFNET_REVISION) и git commit MatAnyone в requirements.txt. Для автономного запуска после первичной загрузки можно выставить `HF_HUB_OFFLINE=1`; кеш Hugging Face должен уже содержать все файлы. Не выставляйте GPU-сервис в интернет.

## 3. Создайте Telegram-бота

1. В Telegram откройте [@BotFather](https://t.me/BotFather), команда `/newbot`.
2. Задайте имя и уникальный username, сохраните токен только у себя.
3. Откройте второй терминал и запустите C#-бот. На Windows можно использовать отдельный PowerShell при запущенном GPU-сервисе в WSL2 (обычно localhost пробрасывается автоматически). Если это не работает, установите .NET SDK в WSL и запускайте оба процесса внутри WSL.

**PowerShell** — токен запрашивается интерактивно вместо записи в код:

```powershell
$env:TELEGRAM_BOT_TOKEN = Read-Host "Токен от BotFather"
dotnet build bot/StickerBot.csproj -c Release
dotnet run --project bot/StickerBot.csproj -c Release
```

**Bash:**

```bash
read -rsp 'Telegram token: ' TELEGRAM_BOT_TOKEN; echo
export TELEGRAM_BOT_TOKEN
dotnet build bot/StickerBot.csproj -c Release
dotnet run --project bot/StickerBot.csproj -c Release
```

4. Откройте нового бота в Telegram, отправьте `/id`. Получите собственный числовой ID.
5. Остановите C#-бота Ctrl+C и задайте список разрешённых пользователей. Перезапустите. Для одного пользователя:

```powershell
$env:ALLOWED_USER_IDS = "123456789" # замените на ваш ID
dotnet run --project bot/StickerBot.csproj -c Release
```

Или в Bash:

```bash
export ALLOWED_USER_IDS=123456789
dotnet run --project bot/StickerBot.csproj -c Release
```

6. Отправьте боту `/start`, затем фото или видео. Чтобы избежать сжатия, фото отправляйте как файл.

Если сознательно решили сделать бота общедоступным, задайте `ALLOW_EVERYONE=1`. По умолчанию доступ к GPU закрыт: без списка разрешённых ID работает команда /id, но обработка запрещена. Бот отвечает только в личных чатах. Не запускайте две копии бота с одним токеном и не оставляйте активный webhook.

## 4. Настройка

Переменные окружения задаются **до** запуска соответствующего процесса.

| Переменная | По умолчанию | Назначение |
|---|---|---|
| TELEGRAM_BOT_TOKEN | — | Токен BotFather (C#) |
| ALLOWED_USER_IDS | пусто | Список ID через запятую (C#) |
| ALLOW_EVERYONE | 0 | 1 — публичный доступ (C#) |
| WORKER_URL | http://127.0.0.1:8765 | Локальный URL (C#) |
| VIDEO_FPS | 20 | Частота обработки 10–30 (GPU worker) |
| VIDEO_SIDE | 768 | Длинная сторона входа для MatAnyone, 384–1024 |
| STICKER_OUTLINE | 3 | Толщина белой обводки, 0–10 px |
| MAT_WARMUP | 5 | Повторы первого кадра (1–15) |
| MAT_FP16 | 1 | 0 отключает FP16-автокаст MatAnyone, полезно при артефактах |
| BIREFNET_MODEL | ZhengPeng7/BiRefNet | Официальная модель или локальный путь |
| BIREFNET_REVISION | не задана | Проверенная ревизия модели HF |
| MATANYONE_MODEL | PeiqingYang/MatAnyone | Модель HF или локальная директория |
| HF_HUB_OFFLINE | 0 | 1 — работать с уже скачанными весами |
| FFMPEG / FFPROBE | ffmpeg / ffprobe | Путь к исполняемым файлам |

Для 12 ГБ VRAM начните с 768 и 20 FPS. Если видеопамяти мало, используйте `VIDEO_SIDE=576` или `512`. При быстром движении можно поднять FPS до 24–30, но вырастет время обработки. Ограничение в 5 секунд для фото — цель, а не гарантированный SLA: модель, PNG/WebP и исходный размер нужно измерить на реальном ПК. Видео может обрабатываться дольше.

### Измерение скорости без Telegram

Пока worker запущен:

```bash
python scripts/benchmark.py photo ./sample.jpg --repeat 3
python scripts/benchmark.py video ./sample.mp4 --repeat 1
```

Скрипт измеряет весь локальный конвейер, включая загрузку файла, работу модели, отрисовку, кодирование и HTTP. Повторный запуск показывает прогретую скорость. Возвращённый WEBP/WEBM сохраняется рядом. Это не включает время скачивания/отправки через сеть Telegram и ожидания в очереди.

Также можно вызвать API вручную:

```bash
curl --fail -X POST -H "Content-Type: application/octet-stream" --data-binary @sample.jpg http://127.0.0.1:8765/v1/sticker/photo -o sticker.webp
curl --fail -X POST -H "Content-Type: application/octet-stream" --data-binary @sample.mp4 http://127.0.0.1:8765/v1/sticker/video -o sticker.webm
```

## 5. Проверки

```bash
python -m pip install httpx
python tests/test_pipeline.py
```

Шесть тестов выполняются с искусственными масками, без CUDA: WEBP и прозрачность, общий кроп и движение объекта, отклонение пустой маски, VP9 и декодирование alpha, обрезка видео до 3 секунд, ограничения и ошибки HTTP. Для тестов нужен FFmpeg с libvpx-vp9 и libx264.

Для полной приёмки на целевой машине:

1. Соберите C# проект: `dotnet build bot/StickerBot.csproj -c Release`.
2. Проверьте endpoint /health с реальными моделями.
3. Отправьте фото человека с волосами, животного и предмета. Убедитесь в корректном альфа-канале, размере файла и скорости на RTX.
4. Отправьте три секунды видео с движением. Проверьте, что объект не мерцает и обрезка не меняется между кадрами.
5. В Telegram результат должен выглядеть как стикер, а не обычное видео или документ.
6. Проверьте два последовательных запроса, неподдерживаемый формат, слишком большой файл и отказ для неразрешённого ID.

## 6. Ограничения MVP

- Обрабатывается начало видео (до 3 секунд). Выбор интервала, бесшовная петля, ручное выделение объекта и редактирование стикерпаков не включены.
- MatAnyone отслеживает то, что выделено на первом кадре; при резко меняющемся плане, перекрытии объекта, плохой начальной маске либо появлении нового объекта возможны ошибки. Не гарантируется отсутствие мерцания во всех видео. RGB берётся из исходных кадров; на тонких полупрозрачных краях возможен цветовой ореол от старого фона.
- Публичный Bot API ограничивает скачивание примерно 20 МБ; проект сознательно ставит предел 20 000 000 байт. Большие исходники требуют локального Bot API сервера или предварительного сжатия.
- Хранение очереди в памяти, поэтому при перезапуске незавершённые задания теряются. Подходит для личного использования, не для production-сервиса с большим трафиком.
- Маттинг видео может занять десятки секунд; повторные попытки сжатия увеличивают время.
- Веса моделей скачиваются пользователем отдельно и не входят в архив.
- MatAnyone распространяется для **некоммерческого** применения по S-Lab License 1.0; для коммерческой эксплуатации потребуется разрешение правообладателей. BiRefNet (первая версия) — MIT. FFmpeg и другие зависимости имеют собственные лицензии.

## Источники и документация

- [Telegram: Sticker requirements](https://core.telegram.org/stickers)
- [Telegram: VP9/WebM encoding](https://core.telegram.org/stickers/webm-vp9-encoding)
- [Telegram Bot API](https://core.telegram.org/bots/api)
- [BiRefNet](https://github.com/ZhengPeng7/BiRefNet) / [модель](https://huggingface.co/ZhengPeng7/BiRefNet)
- [MatAnyone](https://github.com/pq-yang/MatAnyone) / [лицензия](https://github.com/pq-yang/MatAnyone/blob/main/LICENSE)
- [PyTorch: официальные CUDA-колёса](https://pytorch.org/get-started/previous-versions/)
