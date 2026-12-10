# Deswin Contact API

Minimal API (.NET 10), принимающий заявки с формы сайта DESWIN и отправляющий их на почту.
Заявка сохраняется на диск **до** попытки отправки, поэтому приём заявок не зависит от
доступности SMTP: письма досылаются позже фоновым воркером.

## Эндпоинты

| Метод | Путь           | Назначение                                     |
|-------|----------------|------------------------------------------------|
| GET   | `/health`      | Проверка живости + количество заявок в очереди |
| POST  | `/api/contact` | Приём заявки (лимит 5 запросов / 10 минут / IP) |

`POST /api/contact` отвечает `202 Accepted`, если заявка валидна и записана в очередь:

- `{"status":"sent"}` — письмо ушло сразу;
- `{"status":"queued"}` — SMTP недоступен или не настроен, заявка сохранена и будет дослана.

`400` — ошибки валидации, `429` — превышен лимит частоты, `503` — не удалось записать
заявку на диск (единственный реальный отказ).

## Очередь заявок (outbox)

`ContactOutbox` — файловая очередь, `ContactOutboxWorker` — фоновая досылка.

```
outbox/
  pending/    ожидают отправки
  sent/       отправлены (удаляются через Outbox:RetentionDays)
  corrupt/    нечитаемые файлы (перемещаются для разбора)
```

Каждый файл — `<дата>-<guid>.json` с полями `receivedAtUtc`, `attempts`, `request`.
Запись атомарная (временный файл + `File.Move`), поэтому падение процесса не оставит
недописанный JSON. Повторные попытки идут каждые `Outbox:RetrySeconds`; если самая старая
заявка ждёт больше часа, в лог пишется предупреждение с просьбой проверить настройки SMTP.

### Настройки

```json
"Outbox": {
  "Directory": "outbox",
  "RetrySeconds": 60,
  "RetentionDays": 30
}
```

В Docker каталог `/app/outbox` подключён как volume, поэтому очередь переживает
пересборку контейнера.

### Как включить отправку почты позже

Достаточно заполнить `Smtp__Username` и `Smtp__Password` (и при необходимости `Smtp__Host`,
`Smtp__Port`, `Smtp__FromEmail`, `Smtp__ToEmail`) и перезапустить только API:

```bash
docker compose up -d contact-api
```

Всё, что накопилось в `pending/`, уйдёт в течение минуты. Проверить, сколько ждёт:

```bash
curl http://127.0.0.1/health
docker compose exec contact-api ls -la /app/outbox/pending
```

## Локальный запуск

```bash
dotnet run
```

Порт 5000 (`Properties/launchSettings.json`). Секреты SMTP локально:

```bash
dotnet user-secrets set "Smtp:Username" "noreply@deswin.ru"
dotnet user-secrets set "Smtp:Password" "..."
```

Без них API всё равно принимает заявки и пишет их в `outbox/pending`.

## Переменные окружения

| Переменная                 | Пример                |
|----------------------------|-----------------------|
| `ASPNETCORE_ENVIRONMENT`   | `Production`          |
| `ASPNETCORE_URLS`          | `http://+:8080`       |
| `Smtp__Host`               | `mail.hosting.reg.ru` |
| `Smtp__Port`               | `465` (или `587`)     |
| `Smtp__Username`           | `noreply@deswin.ru`   |
| `Smtp__Password`           | пароль ящика          |
| `Smtp__FromEmail`          | `noreply@deswin.ru`   |
| `Smtp__FromName`           | `DESWIN`              |
| `Smtp__ToEmail`            | адрес получателя      |
| `Smtp__TimeoutSeconds`     | `20`                  |
| `Outbox__Directory`        | `/app/outbox`         |
| `Outbox__RetrySeconds`     | `60`                  |
| `Outbox__RetentionDays`    | `30`                  |
| `RateLimit__PermitLimit`   | `5`                   |
| `RateLimit__WindowMinutes` | `10`                  |

## Docker

```bash
docker build -t deswin-contact-api .
docker run --rm -p 8080:8080 -v deswin-outbox:/app/outbox --env-file ../Deswin-site/api.env deswin-contact-api
```

Порт наружу публиковать не нужно: в проде к API обращается только Nginx сайта.
