# План работ и делегирование

Обновлено: 7 декабря 2026. Проверки и ограничения среды — `verification.md`.

Результаты и ограничения в разделах инкрементов относятся к соответствующим прогонам.
Ранние незакрытые пункты отражают состояние на момент того инкремента; актуальные
оставшиеся работы перечислены в общем плане и разделах v0.2 ниже. Результаты
Windows Agent и Telemetry History получены до интеграции и не являются результатом
общего прогона объединённой ветки.

## Выполнено в стартовом инкременте

- [x] Изучен и удалён старый Python/FastAPI scaffold; исходники сохранены в `/tmp/controlsystem-legacy-20261122.tar.gz`.
- [x] Проверены SDK/Git/Docker/PostgreSQL; создана solution и четыре проекта .NET 10.
- [x] Определены границы, ADR, требования, API и модель данных.
- [x] Heartbeat, device list, server-time Online/Offline, validation.
- [x] Индивидуальные agent tokens, operator API policy, UI login/logout, TLS и CSRF.
- [x] Windows collector и явно включаемый macOS simulator; timeout/backoff.
- [x] Blazor список и автообновление через Interactive Server / SignalR.
- [x] PostgreSQL EF store, начальная миграция; отдельный dev/test InMemory store.
- [x] xUnit unit и HTTPS integration-тесты, скрипт локальной настройки.
- [x] Независимое read-only архитектурное review, исправления валидации uptime и TLS intermediates.
- [ ] Git init — заблокирован запретом записи в `.git`, выполнить в обычном терминале.
- [ ] Полная сборка Blazor assets и стандартный test runner в обычной среде.
- [ ] End-to-end browser/HTTPS и реальная БД/Windows — до приёмки Monitoring Core.

## Стабилизация v0.1: SignalR cookie challenge

- [x] Исправлено ошибочное ожидание 302 для `POST /_blazor/negotiate`: правильный статус без operator cookie — 401 по поведению ASP.NET Core 10.
- [x] Уточнён API-контракт: страница `/` возвращает 302 на вход, служебный SignalR endpoint — 401.
- [x] Добавлены регрессии настоящего CookieAuthenticationHandler на маршрутах приложения: `/` → 302, `/_blazor/negotiate` → 401; после operator login HTTPS negotiation возвращает 200 JSON.
- [x] Полная сборка solution без отключения Blazor assets: 0 ошибок, 0 предупреждений.
- [x] Полный прямой прогон xUnit: 25 тестов, 22 passed, 3 failed при подготовке HTTPS (`AppleCrypto.CreateTemporaryKeychain`), 0 skipped. Обе новые регрессии cookie challenge прошли.
- [ ] Подтвердить 25/25 в обычном терминале. Здесь стандартный `dotnet test` прерван до тестов: VSTest socket bind получает `SocketException (13): Permission denied`; HTTPS fixture отдельно упирается в AppleCrypto, до HTTP-запросов.

## Security Hardening: cookie и Blazor circuit

- [x] В отдельном worktree от main воспроизведены сохранение authenticated principal после expiry cookie и replay cookie после logout (настоящий handler + зарегистрированный Blazor provider).
- [x] Серверные UI-сессии: expiry, отзыв при logout, отказ при replay и перезапуске.
- [x] Повторная проверка circuit раз в секунду; Home проверяет доступ до/после чтения и скрывает защищённый UI.
- [x] Независимое read-only review специализированным reviewer; блокирующих замечаний по коду и регрессиям нет.
- [x] Итоговый dotnet build: 0 warnings/errors; dotnet test: 32 passed, 0 failed, 0 skipped (7 новых регрессий).
- [x] Browser/WebSocket E2E с двумя вкладками: обновление UI и reconnect после expiry/logout; см. `browser-e2e.md`.

- [x] Интеграция Dashboard из `origin/main` (`2e8d6c3`), 24 ноября 2026: оба раздела задач и все исправления Home сохранены; адаптирован DI harness DashboardTests. Итоговый build: 0 warnings/errors; tests: 37 passed, 0 failed, 0 skipped (7 Security + 5 Dashboard регрессий).

Подробности воспроизведения, регрессии, результаты и ограничения: `security-hardening.md`.

## Dashboard Improvements — 23 ноября 2026

- [x] Исправлено Razor-выражение версии агента: `v@(device.AgentVersion)` выводит фактическое значение.
- [x] Уточнена подпись RAM (занято / всего), пустые диски обозначены прочерком; Offline поясняет, что показан последний снимок.
- [x] При ошибке первого чтения не показывается ложное ожидание первого heartbeat.
- [x] Добавлены 5 регрессионных UI-тестов: версия, CPU/RAM/диски в en-US и ru-RU, uptime, прогрев CPU, Online/Offline на границе 35 секунд, ошибка чтения, повторный рендер и восстановление.
- [x] Frontend проверил цикл обновления и disposal; независимый read-only reviewer не обнаружил дефектов. API, DTO, авторизация и Windows Agent не изменены.
- [x] В worktree `dashboard-improvements`, ветка `codex/dashboard-improvements`: `dotnet build ControlSystem.sln` — 0 warnings / 0 errors; `dotnet test ControlSystem.sln` — 30 passed / 0 failed / 0 skipped (946 ms). Выполнено вне sandbox после зависания sandbox-запуска без вывода.
- [x] Реальный пятисекундный таймер и SignalR/reconnect проверены Browser E2E ниже. Статический renderer сам по себе не запускает OnAfterRenderAsync и timer.
- [ ] Отдельно проверить отмену timer после закрытия circuit и истечения retention timeout; Browser E2E этой задачи проверяет прекращение чтений после logout/expiry.

## v0.2 — Browser E2E Validation, 24 ноября 2026

- [x] Изучены circuit/session guards и существующие авторизационные тесты; frontend помог с browser-сценариями и DI harness.
- [x] Добавлен отдельный opt-in Playwright/xUnit проект: настоящий Chrome + Kestrel HTTPS, runtime tokens, ephemeral DataProtection, явно выбранный Testing/InMemory и counting store.
- [x] Login, anonymous access, logout в двух вкладках, cookie replay, expiry, независимые сессии, live refresh и reconnect без reload с сохранением circuit.
- [x] Offline → logout/expiry → reconnect: отказ negotiation, запрет новых telemetry reads и отсутствие нового marker в DOM/входящих frames с положительным контролем observer.
- [x] Отрицательный browser TLS control с недоверенным self-signed сертификатом; TLS/hostname validation не отключаются.
- [x] Воспроизводимый Mac запуск: `scripts/browser-e2e.sh` и `docs/browser-e2e.md`; E2E запускается отдельно от solution и не скрывает отсутствие prerequisites через skip.
- [x] Финальные проверки вне sandbox: `dotnet build ControlSystem.sln` — exit 0, 0 warnings/errors; `dotnet test ControlSystem.sln` — 37 passed / 0 failed / 0 skipped, 4 s; Browser E2E — 9 passed / 0 failed / 0 skipped, 95 s. Всего 46 passed. Независимое read-only reviewer review: блокирующих замечаний нет; `git diff --check` — exit 0.
- Ограничения: ранее доставленный offline DOM не отзывается; packet loss/blackhole, reconnect storm, длительный soak и disposal после circuit retention timeout не проверены. PostgreSQL/Windows вне этого прогона.
- Product/Contracts/Agent не изменены. Commit, push, merge, deployment не выполнялись.

## Следующие независимые задачи

| Приоритет | Задача / агент | Область владения | Критерий готовности |
|---|---|---|---|
| P0 | Windows verification | Agent/Telemetry, отдельный отчёт | Осталась нативная приёмка Windows 10/11: CPU/RAM/диски/uptime, SCM stop/start/recovery, ACL/EventLog, перезагрузка и soak; подготовка и cross-publish завершены, см. Windows Agent Validation |
| P0 | PostgreSQL verification | Integration-тесты, отдельный test DB | Миграции/concurrent upsert/rollback/host restart проверены в Telemetry History; остаются disconnect/readiness при сбое БД, backup/restore и crash recovery на целевой среде |
| P0 | Security review, read-only | Отчёт без изменения общих файлов | Bearer/cookie границы, CSRF, hub auth, TLS, secrets/ACL, ограничение запросов |
| P1 | UI verification/accessibility | Components, wwwroot | Реальный browser E2E: login, online/offline, reconnect, stale/error состояния, mobile и клавиатура |
| P1 | Нагрузочный/soak тест | scripts/load + отчёт | 100 UUID, 10 s interval, 24 h, latency/error rate/CPU/RAM/БД, reconnect storm |
| P1 | Deployment/operations | docs/deployment, packaging | TLS renewal, config ACL, Windows service recovery, серверный service, keyring, runbook |

Contracts, `Program.cs`, csproj/solution, общие конфиги и миграции изменяет один интегратор.
Агенты согласуют предложения заранее; никакого параллельного редактирования этих файлов.
Для БД тестов сначала использовать существующий schema; изменения миграций — отдельный последовательный шаг.
Любое продуктовое изменение после review проходит общую сборку и тесты.

## После приёмки Monitoring Core

1. Для реализованной истории с retention и индексами: production-size soak, operational metrics и агрегации; результаты и оставшиеся проверки — в разделе Telemetry History ниже.
2. Provisioning/revoke/rotate tokens, operator accounts/RBAC и аудит.
3. Процессы Unity/Resolume/vvvv: discovery по allowlist, PID/session, статус и restart detection.
4. Температуры: выбор доверенного источника, thresholds/hysteresis и модель unavailable.
5. Прогноз дисков на истории, оценка confidence и отсутствие данных.
6. Разрешённые приложения: allowlist IDs, ограниченные параметры, права, аудит и идемпотентные команды.
7. AI-анализ логов: только после стабильного Monitoring Core; предварительная очистка чувствительных данных.

## v0.2 — Windows Agent Validation, 27 ноября 2026

- [x] Отдельный worktree от main: windows-agent-validation, ветка codex/windows-agent-validation.
- [x] Аудит Agent/Contracts/lifecycle с windows_agent и независимым read-only reviewer.
- [x] Исправлены CPU unavailable/processor groups, валидация обязательных метрик, версия сборки, token validation, HTTP response buffering и backoff.
- [x] Успешный self-contained win-x64 cross-publish; подготовлены publish script и инструкции LocalService/ACL/EventLog/SCM recovery/update/rollback/removal.
- [x] Финальные restore/build/test: exit 0; build 0 warnings/errors; tests 56 passed / 0 failed / 0 skipped (19 новых Agent cases). Независимый read-only reviewer: блокирующих замечаний нет.
- [ ] Нативная приёмка Windows 10/11: метрики, SCM stop/recovery, EventLog/ACL, reboot, TLS/network faults и 24h soak. macOS fake-тесты и cross-publish её не заменяют.
- Подробности и пошаговый acceptance checklist: `windows-agent.md`. Server/Contracts/EF/Dashboard не изменены. Commit/push/merge/deployment не выполнялись.

## v0.2 — Telemetry History, 27 ноября 2026

- [x] Изучены EF/миграции: ранее сохранялся только latest, все метрики уже были в JSON.
- [x] Additive TelemetryHistory, атомарная запись history/latest, bigint PK и индексы device/time/id и time/id.
- [x] Opt-in retention, строгий server-time cutoff, ограниченные пакеты, проверка настроек и readiness схемы.
- [x] Backend: 8 PostgreSQL integration + unit конфигурации; миграции/сохранение прежних данных, конкуренция, rollback, retention, HTTPS host restart, perf smoke.
- [x] Реальный PostgreSQL 17: полная сборка 0 warnings/errors, тесты 46 passed / 0 failed / 0 skipped.
- [x] Независимый architect review; замечания исправлены, блокирующих нет; git diff --check прошёл.
- [ ] Production-size soak, autovacuum/bloat/WAL, backup/restore и crash recovery на целевой среде.

Архитектура, настройки, измерения и ограничения: [telemetry-history.md](telemetry-history.md).
Agent, Dashboard, API DTO и безопасность не изменены. Commit/push/merge не выполнялись.


## v0.3 — Device Telemetry History & Charts, 7 декабря 2026

- [x] Отдельный worktree от обновлённого origin/main, ветка feat/device-history-charts.
- [x] Read-only architect: согласованы серверные контракты, bounded streaming, отсутствие миграции.
- [x] Технический план сохранён до реализации в device-history-charts.md.
- [x] PostgreSQL reader: UUID/[start,end), time/Id order, factory, AsNoTracking, row/text budgets.
- [x] Агрегация 1h/6h/24h: nullable CPU/RAM/disks, 360/360/288 buckets, явный LimitExceeded/Unavailable.
- [x] DeviceDetails, локальные Chart.js и accessible текстовые данные; 15 UI/session tests и 2 chart lifecycle tests.
- [x] Restore exit 0; build 0 warnings/errors; solution 106 passed / 0 failed / 0 skipped (13 реальных PG); Browser E2E 12 passed / 0 failed / 0 skipped; reviewer: блокирующих нет.
- [x] Self-contained Windows Agent win-x64 cross-publish: exit 0.

Точные результаты итогового прогона и оставшиеся риски: [device-history-charts.md](device-history-charts.md).
Commit/push/merge/deployment не выполнялись.

## v0.4 — Windows Process Monitoring, 12 декабря 2026

- [x] Аддитивные DTO v1, проверка legacy JSON и HTTPS, ограничение тела, OmittedDueToSize.
- [x] Allowlist, Windows collector, симулятор, Dashboard и карточка с защищённым чтением истории.
- [x] PostgreSQL 17, [замеры за 24 часа и инструкция](windows-process-monitoring.md).
- [x] Сборка без ошибок и предупреждений, 138/138 тестов решения, включая 16 с PostgreSQL.
- [x] Browser E2E с доверенным TLS 13/13, self-contained win-x64 publish, read-only review.
- [ ] Windows 10 и 11 вручную и под LocalService, проверка интерактивных сессий и handles.
- [ ] До использования 16 × 16 с полной историей решить вопрос суточного объёма свыше 64 MiB.
