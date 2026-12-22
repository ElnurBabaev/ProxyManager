# Proxy Manager для Windows

Нативное настольное приложение на **C# / .NET 8 (WPF)** для управления прокси-серверами (**HTTP**, **HTTPS**, **SOCKS5**) с безопасным сохранением логина и пароля через **Windows DPAPI** и встроенным **локальным прокси-мостом**, который автоматически подставляет учётные данные без всплывающих окон авторизации в браузерах и Windows.

## Скачать готовую программу (Windows x64)

- **[ProxyManager-win-x64-standalone.zip](release/ProxyManager-win-x64-standalone.zip)** (~64 МБ) — полностью автономный единый `ProxyManager.exe`, ничего дополнительно устанавливать не нужно. Распакуйте и запускайте.
- **[ProxyManager-win-x64-compact.zip](release/ProxyManager-win-x64-compact.zip)** (~139 КБ) — компактная сборка (требует установленного **.NET 8 Desktop Runtime**).

Чтобы скачать отдельный архив на GitHub, откройте его по ссылке выше и нажмите **Download raw file**.

## Возможности

- **Поддержка HTTP, HTTPS и SOCKS5 прокси** (включая RFC 1929 авторизацию логином/паролем для SOCKS5 и удалённый DNS через `ATYP=0x03`).
- **Безопасное хранение паролей (Windows DPAPI)**:
  - Пароли шифруются через `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)`.
  - В файле `%LocalAppData%\ProxyManager\profiles.json` открытый пароль никогда не сохраняется.
  - Файл, скопированный в другой профиль Windows или на другой ПК, невозможно расшифровать без исходного ключа пользователя.
- **Встроенный локальный прокси-мост (`127.0.0.1:<порт>`)**:
  - Автоматически прописывается в системный прокси Windows (`HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings`) с обновлением WinINet.
  - Подставляет заголовок `Proxy-Authorization: Basic` для HTTP/HTTPS-прокси и выполняет авторизацию RFC 1929 для SOCKS5.
  - При ошибке авторизации на удалённом прокси возвращает браузеру `502 Bad Gateway` (а не `407`), чтобы не появлялось системное окно запроса пароля, и не пишет пароль в журнал.
  - Поддерживает горячее переключение профиля без перезапуска сокета и статистику соединений/трафика в реальном времени.
- **Защита от зависшего системного прокси**:
  - Перед включением прокси сохраняется снимок исходных настроек в `original-proxy-backup.json`.
  - При нормальном выходе, завершении сеанса Windows, критической ошибке или следующем запуске после аварийного закрытия исходные настройки восстанавливаются автоматически.
  - Дополнительно есть кнопка «Сбросить системный прокси Windows».
- **Проверка прокси**: доступность, задержка (мс), внешний IP и отдельная диагностика ошибки авторизации (`AuthFailed`).
- **Импорт и экспорт**:
  - Поддерживаемые форматы импорта: `ip:port:user:pass` (включая `:` в пароле), `scheme://user:pass@host:port`, `socks5h://...`, `socks5:host:port:user:pass`, `user:pass@host:port`, `host:port`, `[ipv6]:port`.
  - В экспорте опция включения паролей открытым текстом **выключена по умолчанию**.
- **Список исключений (Bypass)**: поддержка `<local>`, `localhost`, `127.0.0.1`, `[::1]`, масок `*` (например `*.local`, `192.168.*`) и IPv4 CIDR (`10.0.0.0/8`).
- **Системный трей и автозапуск**: сворачивание при закрытии окна, быстрое переключение профилей из контекстного меню трея, защита от двойного запуска (`Mutex`), автозапуск с Windows с ключом `--minimized`.

## Структура проекта

```text
ProxyManager/
├── ProxyManager.sln
├── src/
│   ├── ProxyManager.Core/       # Модели, хранилище, парсер/экспорт, BypassMatcher, SOCKS5, прокси-мост, проверка
│   └── ProxyManager.App/        # WPF UI, ViewModels, DPAPI, реестр Windows, WinForms NotifyIcon
├── tests/
│   └── ProxyManager.Core.Tests/ # Юнит- и loopback-интеграционные тесты (xUnit)
├── scripts/
│   └── publish-win64.ps1        # Скрипт публикации ProxyManager.exe
└── README.md
```

## Запуск и сборка на Windows

### Требования
- Windows 10 / 11 (x64).
- Для запуска framework-dependent сборки (`dist\win-x64\ProxyManager.exe`): **.NET 8 Desktop Runtime (x64)**.
- Для самостоятельной сборки из исходного кода: **.NET 8 SDK** (или новее с поддержкой `net8.0-windows`).

### Публикация `.exe`

Обычная компактная сборка (требует .NET 8 Desktop Runtime):
```powershell
.\scripts\publish-win64.ps1
```

Автономный `.exe` без требования устанавливать .NET Runtime:
```powershell
.\scripts\publish-win64.ps1 -SelfContained
```

Или напрямую через `dotnet`:
```powershell
dotnet publish src/ProxyManager.App/ProxyManager.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist/win-x64
```

### Запуск тестов

```bash
dotnet test tests/ProxyManager.Core.Tests/ProxyManager.Core.Tests.csproj --verbosity normal
```

## Безопасность

- Пароли в JSON зашифрованы через Windows DPAPI (`CurrentUser`).
- В журнале событий и заголовках диагностики выводятся только маскированные адреса (`ToMaskedUri()` без пароля).
- Локальный прокси-мост слушает **только** `127.0.0.1` и недоступен из локальной сети.
