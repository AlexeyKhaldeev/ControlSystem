# v0.3 — Device Telemetry History & Charts

## Технический план до реализации

1. Сохранить схему записи, Contracts, миграции и публичный API.
2. Серверный reader: отдельный DbContext через factory, AsNoTracking, UUID и полуоткрытый диапазон [serverNow-period, serverNow), стабильный порядок LastSeenAtUtc/Id по существующему индексу.
3. Потоковое чтение с жёсткими лимитами количества строк и JSON; при превышении явный LimitExceeded без частичных графиков. InMemory явно Unavailable.
4. Агрегация CPU/RAM/disks в 360/360/288 интервалов (10/60/300 секунд); пропуски null, CPU только допустимые ненулевые samples, RAM used и disk free в GiB.
5. DeviceDetails с проверкой серверной UI-сессии до/после ожиданий, отменой при завершении сессии, защитой от устаревших результатов. Chart.js 4 локально с лицензией, JS isolation и cleanup; доступная таблица, UTC.
6. Unit/PG/UI security tests; restore/build/test, Windows self-contained publish, независимый read-only review. Реальные PG/browser результаты отдельно от skipped.

Владение: backend — новые reader/service и backend tests; затем frontend — Components/wwwroot и новые UI tests; главный агент — Program.cs и документация. Архитектор и reviewer только читают. Разработка компонентов выполняется последовательно в отдельном worktree feat/device-history-charts.


## Диапазоны и агрегация

Конец фиксируется одним вызовом TimeProvider.GetUtcNow(); начало = конец минус 1, 6
или 24 часа. Интервал полуоткрытый [start,end): sample на start включён, на end исключён.
Границы не округляются к календарным минутам. Timestamp точки — начало bucket UTC.
1h: 360 × 10 s; 6h: 360 × 60 s; 24h: 288 × 300 s.

CPU — среднее finite значений 0–100; null не участвует, 0 участвует. RAM — среднее
(totalBytes − availableBytes) / 1073741824. Диски — среднее freeBytes / 1073741824
по присутствующим наблюдениям каждого тома. Сопоставление Windows volume names
без учёта регистра. Отсутствие диска не равно нулю; bucket без наблюдений = null.
Графики сохраняют разрывы; accessible таблица показывает UTC и единицы.

## Ограничения чтения

Максимум 10 000 строк плюс одна для обнаружения превышения; обычные сутки по 10 s —
8 640 samples. Дополнительно максимум 64 MiB суммарного UTF-8 JSON, 65 536 символов
на одну строку и 128 уникальных исторических имён дисков. Projection CASE отбрасывает
oversized text до передачи в приложение (максимум 256 KiB UTF-8 на строку).
Превышение byte budget обнаруживается после получения очередной ограниченной строки:
фактическая передача до остановки — не более 64 MiB + 256 KiB JSON (плюс поля
Id/timestamp и протокол). Sentinel для row limit также не больше одной строки.
Потоковое чтение не удерживает весь JSON; накопители ограничены buckets × disk names.
При любом превышении — LimitExceeded и пустой набор точек, без скрытой потери данных.
Высокочастотный heartbeat или большие payload могут потребовать более короткий диапазон.
Ошибки чтения/повреждённый JSON дают error, без fallback. InMemory даёт Unavailable.
Запрос ограничен 30 s; отмена пользователя/circuit передаётся до EF/Npgsql.

## Локальная проверка

Требуются .NET 10 и PostgreSQL 17. Для сервера применить существующие миграции отдельной
maintenance-командой; настройки TLS/operator/agent credentials — по deployment документации.
Запустить сервер с Database:Provider=PostgreSql и ConnectionStrings__Monitoring.
После HTTPS login выбрать hostname в Dashboard, переключить 1h/6h/24h и диск, нажать
«Обновить». Устройство без истории имеет Empty; неизвестный UUID — «Устройство не найдено».
Offline показывает последний snapshot, а не утверждает актуальность метрик.

Для тестов задать CONTROLSYSTEM_TEST_POSTGRES к отдельной тестовой БД (CREATE SCHEMA),
затем dotnet restore/build/test ControlSystem.sln. Каждый PG-тест изолирует схему.
Browser suite запускается отдельно scripts/browser-e2e.sh с доверенным localhost PEM/key;
TLS bypass запрещён. Локальный Chart.js 4.4.9 и MIT license включены в wwwroot/vendor.


## PostgreSQL performance smoke, 7 декабря 2026

PostgreSQL 17 в отдельном локальном Docker container, отдельная тестовая БД;
каждый тест создаёт/удаляет свою schema. Новые backend tests: 24 passed / 0 failed /
0 skipped, включая 5 реальных PG tests. Обычные сутки: 8640 samples → 288 bins,
чтение + агрегация 149.77 ms. EXPLAIN (ANALYZE, BUFFERS) ограниченной проекции:
Bitmap Index Scan по IX_TelemetryHistory_DeviceId_LastSeenAtUtc_Id, 36 строк,
38 shared hits, sort 34 kB, planning 0.088 ms, execution 0.057 ms;
сервисная агрегация этого диапазона 18.51 ms.

Это тёплый локальный synthetic smoke, не production SLA. Не проверены 100 параллельных
операторов, 30-дневный объём, disk/WAL/bloat, длительный soak и WAN/reconnect storm.

## Воспроизводимый запуск Dashboard

Из корня worktree, подробности PostgreSQL/TLS — в README.md:

```sh
python3 scripts/dev-setup.py
source .local/dev.env
# Задать POSTGRES_PASSWORD и запустить отдельный PostgreSQL согласно README.
docker compose up -d db
export Database__Provider=PostgreSql
# ConnectionStrings__Monitoring задаётся локально, с учётными данными dev-БД.
dotnet run --no-launch-profile --project src/ControlSystem.Server -- --Database:ApplyMigrations=true
dotnet run --no-launch-profile --project src/ControlSystem.Server
```

Во втором терминале загрузить тот же .local/dev.env и запустить
`dotnet run --no-launch-profile --project src/ControlSystem.Agent -- --simulate`.
В браузере, доверяющем публичному dev CA, открыть https://localhost:7443, войти
локальным operator key, выбрать hostname. Проверить CPU/RAM/free disk, 1h/6h/24h,
выбор диска, таблицы и refresh. Первый sample CPU может быть null; история начинается
после сохранения heartbeat, данные до первой записи восстановить нельзя.
InMemory специально сообщает о недоступной истории.

## Границы готовности

Протокол/Contracts, EF-модель, миграции, запись heartbeat и retention сохранены.
Новые production REST endpoints, remote commands, AI и экспорт не добавлены.
Commit/push/merge/deployment не выполнялись. Изменения готовы к рассмотрению в PR
после перечисленных итоговых проверок; создание commit/PR и публикация — отдельное действие.
Нативный Windows acceptance и production-size soak остаются отдельными проверками.


## Итоговая проверка, 7 декабря 2026

| Проверка | Результат |
|---|---|
| dotnet restore ControlSystem.sln | exit 0 |
| dotnet build ControlSystem.sln | exit 0; 0 warnings, 0 errors |
| dotnet test ControlSystem.sln, реальная PostgreSQL test DB | 106 passed, 0 failed, 0 skipped; 4 s |
| Полный Browser E2E, trusted TLS | 12 passed, 0 failed, 0 skipped; 95 s |
| History Browser E2E после финальной визуальной правки | 3 passed, 0 failed, 0 skipped; 10 s |
| Self-contained publish Agent Release/win-x64 | exit 0 |
| git diff --check | exit 0 |
| Независимый reviewer audit | блокирующих замечаний нет |

В solution: 65 прежних + 41 новый case (19 aggregation unit, 5 PostgreSQL reader,
15 DeviceDetails/security, 2 JS lifecycle). Всего 13 настоящих PG tests: 8 прежних
и 5 новых. PostgreSQL cases не skipped, InMemory подмена не использовалась.
Первый browser прогон: 10 passed / 2 failed / 0 skipped из-за проверки ширины до
асинхронного resize Chart.js; синхронизация исправлена, повторный полный suite 12/0/0.
TRX: /private/tmp/controlsystem-v03-results/{solution,browser-final,browser-history-final}.trx.
Desktop/mobile screenshots: /private/tmp/controlsystem-device-history.png и
/private/tmp/controlsystem-device-history-mobile.png; визуально проверены.
Windows cross-publish: /private/tmp/controlsystem-v03-agent-win-x64, нативный запуск
на Windows этим не заменяется. Использован отдельный PostgreSQL17 test container;
после проверки он остановлен, тестовые схемы удалены самими тестами.

## Выводы reviewer

Подтверждены и исправлены P1 (смена диска могла публиковать таблицу со stale principal)
и P2 (поздний JS import мог удержать proxy после disposal). Добавлены регрессии
revoke/expiry и два lifecycle cases; общий import task исключает duplicate proxies.
Идентичность истории проверяется перед/после async auth-check перед публикацией графика.
Параметризация, индекс, bounded memory, factory lifetime, nullable semantics и
сохранение cookie/TLS/heartbeat/миграций проверены. Итог: блокирующих замечаний нет.
Browser использует synthetic reader; PostgreSQL и UI проверяются отдельными слоями.
Не выполнены production-size soak, 100 concurrent operators, reconnect storm и
нативный Windows acceptance. Эти ограничения не считаются пройденными проверками.


## Изменённые файлы

- `docs/api.md`
- `docs/architecture.md`
- `docs/browser-e2e.md`
- `docs/device-history-charts.md`
- `docs/tasks.md`
- `docs/telemetry-history.md`
- `src/ControlSystem.Server/Components/HistoryChart.razor`
- `src/ControlSystem.Server/Components/HistoryChart.razor.js`
- `src/ControlSystem.Server/Components/Pages/DeviceDetails.razor`
- `src/ControlSystem.Server/Components/Pages/Home.razor`
- `src/ControlSystem.Server/Data/PostgresDeviceHistoryReader.cs`
- `src/ControlSystem.Server/Monitoring/DeviceHistoryService.cs`
- `src/ControlSystem.Server/Program.cs`
- `src/ControlSystem.Server/wwwroot/app.css`
- `src/ControlSystem.Server/wwwroot/vendor/chart.js/LICENSE.md`
- `src/ControlSystem.Server/wwwroot/vendor/chart.js/chart.umd.js`
- `tests/ControlSystem.BrowserTests/BrowserHost.cs`
- `tests/ControlSystem.BrowserTests/DeviceHistoryBrowserTests.cs`
- `tests/ControlSystem.Tests/DeviceDetailsTests.cs`
- `tests/ControlSystem.Tests/DeviceHistoryTests.cs`
- `tests/ControlSystem.Tests/HistoryChartLifecycleTests.cs`
- `tests/ControlSystem.Tests/PostgresDeviceHistoryReaderTests.cs`
