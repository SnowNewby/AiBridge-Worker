# AI Bridge Worker 1.1 — Codex CLI
> Этот файл описывает исходную схему запуска без Docker и сохранён как
> техническая справка. Актуальная документация Worker и Docker Compose
> находится в корневом [`README.md`](../README.md).

Проект нацелен на `net10.0`, чтобы собираться установленным у тебя SDK 10 без скачивания reference packs для .NET 8.

Worker читает запросы из Яндекс.Диска, запускает локальный `codex exec`, забирает финальный ответ из stdout/файла и пишет его в `/AI-Bridge/responses`.

## Основная схема

```text
Browser Extension -> Yandex Disk -> Worker -> Codex CLI -> Worker -> Yandex Disk
```

Codex CLI использует собственную сохранённую авторизацию. OpenAI API key для режима `codex-cli` Worker не просит.

## До запуска Worker

1. Установи Codex CLI на сервере.
2. В терминале сервера запусти:

```bash
codex
```

3. Один раз войди через ChatGPT и закрой интерактивный сеанс.
4. Проверь неинтерактивный режим:

```bash
codex exec --ephemeral --sandbox read-only --skip-git-repo-check "Ответь одним словом: работает"
```

На Windows можно запустить `Scripts/test-codex-windows.cmd`.

## Настройка

Основной режим уже включён в `appsettings.json`:

```json
"Provider": "codex-cli"
```

Настройки Codex:

```json
"CodexCLI": {
  "ExecutablePath": "codex",
  "WorkspaceRoot": "workspace",
  "UseIsolatedRunDirectory": true,
  "Sandbox": "workspace-write",
  "Ephemeral": true,
  "SkipGitRepoCheck": true,
  "IncludeConversationHistory": true,
  "KeepRunFiles": true,
  "TimeoutSeconds": 900,
  "Model": ""
}
```

### ExecutablePath

Если `codex` не находится через PATH, укажи полный путь, например:

```json
"ExecutablePath": "C:\\Users\\Snow\\AppData\\Roaming\\npm\\codex.cmd"
```

Worker умеет запускать `.exe`, `.cmd` и `.bat`.

### WorkspaceRoot и режимы каталога

`UseIsolatedRunDirectory: true` создаёт отдельный каталог на запрос:

```text
workspace/runs/<request-id>/
  prompt.md
  result.md
  codex.stdout.log
  codex.stderr.log
  attachments/
```

Это безопасный режим для чата и анализа вложений.

Для работы Codex над настоящим локальным репозиторием поставь:

```json
"WorkspaceRoot": "C:\\Projects\\MyProject",
"UseIsolatedRunDirectory": false,
"SkipGitRepoCheck": false
```

Тогда Codex будет запускаться непосредственно в этом репозитории и сможет менять его файлы в пределах выбранного sandbox.

### Sandbox

- `read-only` — только анализ;
- `workspace-write` — чтение и изменение рабочей папки;
- `danger-full-access` — полный доступ. Не включай без изоляции.

`--full-auto` специально не используется: в новых версиях Codex это устаревший совместимый флаг. Worker передаёт явный `--sandbox`.

## Запуск

```bash
dotnet run
```

При первом запуске Worker выполнит только OAuth Яндекс.Диска. Ключ OpenAI в режиме Codex CLI не нужен.

## Другие провайдеры

Задел сохранён. В `AI.Provider` можно поставить:

- `codex-cli` — основной режим;
- `openai-responses` — прямой OpenAI API;
- `openai-compatible` — DeepSeek, Ollama, LM Studio и совместимые API.

## Безопасность

Codex запускается с правами пользователя, под которым работает Worker. Не запускай Worker от администратора/root без необходимости. Для первого теста используй изолированную папку и `workspace-write` либо `read-only`.


## Выбор модели из расширения

Расширение передаёт `model` в запросе. Worker принимает только модели из `AI.CodexCLI.AvailableModels`; пустое значение использует `AI.CodexCLI.Model` или настройку Codex CLI по умолчанию.


## Синхронизация чатов

Расширение хранит облачный снимок интерфейса в `/AI-Bridge/ui/chats.json`. Worker продолжает хранить модельный контекст отдельно в `/AI-Bridge/conversations/<conversationId>.json`; файл контекста также содержит название чата, выбранную модель и даты создания/обновления. Очистка или удаление чата из расширения удаляет соответствующий контекст Worker.


## Интерактивный App Server

`AI.CodexCLI.Interactive: true` включает `codex app-server`: Worker сохраняет live-статус в `/AI-Bridge/sessions/<requestId>/status.json`, принимает интерактивный ответ через `input.json` и преобразует `1/y`, `2/n`, `3` в типизированные решения `accept`, `decline`, `cancel`.


## Обычный и агентный режимы

Поле запроса `agentMode` выбирает `normal` (`codex exec`) или `agent` (`codex app-server`). Таймауты задаются параметрами `NormalTimeoutSeconds`, `AgentTimeoutSeconds` и `SudoPromptTimeoutSeconds`. По общему таймауту агентный ход получает `turn/interrupt`; обычный процесс завершается принудительно.
