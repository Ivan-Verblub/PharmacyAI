# DataAPI: хранение данных в PostgreSQL

RavenDB заменён на PostgreSQL (EF Core 8 + Npgsql). Логика API, модели и контракты для UI не изменились.

## Настройка

`appsettings.json`:

```json
"ConnectionStrings": {
  "PharmacyDb": "Host=localhost;Port=5432;Database=pharmacy_ai;Username=postgres;Password=postgres"
},
"Postgres": {
  "MaintenanceDatabase": "postgres",
  "InitializeOnStartup": true,
  "CreateDatabaseIfMissing": true,
  "UseTrigramIndexes": true,
  "CommandTimeoutSeconds": 60,
  "CacheDurationSeconds": 300
}
```

Строку подключения можно передать переменной окружения `ConnectionStrings__PharmacyDb`.

## Инициализация при запуске

`Infrastructure/DatabaseInitializer.cs` выполняется до старта фоновых служб и безопасен при повторном запуске:

1. Через служебную базу (`MaintenanceDatabase`) проверяет наличие рабочей базы и создаёт её (`CREATE DATABASE ... ENCODING 'UTF8'`). Нужно право `CREATEDB`; без него создайте базу вручную или выключите `CreateDatabaseIfMissing`.
2. Подключает `pg_trgm` (если есть права) для индексов поиска по подстроке.
3. `CREATE TABLE IF NOT EXISTS` для `units`, `branches`, `products`, `flows`, `stocks`, `recommendations` и `ALTER TABLE ... ADD COLUMN IF NOT EXISTS` для колонок, которых нет в таблицах старой версии.
4. `CREATE INDEX IF NOT EXISTS` для всех индексов.
5. Добавляет филиал `branch-main` и единицы `unit-pcs` и `unit-pack`, если их нет.
6. Нормализует данные (пустой филиал или единица, коэффициент закупки меньше 1). Раньше этим занимался `DataMigrationService`.

Шаги 3–6 выполняются в одной транзакции под `pg_advisory_lock`, поэтому несколько экземпляров API можно запускать одновременно.

## Индексы

| Таблица | Индексы |
|---|---|
| flows | `(product_id, branch_id, date)`, `(branch_id, date)`, `(date)` |
| stocks | `(product_id, branch_id)`, `(branch_id)` |
| recommendations | `(date DESC)`, `(branch_id)`, `(product_id, branch_id)` |
| products | `(name)`, `(unit_id)`, `(purchase_unit_id)` частичный, GIN trgm `(name)` |
| branches | `(name)`, `(code)`, `(is_active)` частичный, GIN trgm `(name)` |
| units | `(name)`, GIN trgm `(name)` |

Внешних ключей нет намеренно: импорт полностью заменяет таблицы (например, товары при существующих движениях), как это было в RavenDB. Ссылочная целостность проверяется в контроллерах.

## Локальный запуск

```bash
docker compose -f docker-compose.postgres.yml up -d
dotnet run --project DataAPI
```
