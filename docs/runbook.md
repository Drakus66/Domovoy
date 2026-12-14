# Domovoy — Runbook (запуск и проверка)

Практическое руководство: поднять стек, запустить эмулятор и прогнать сквозной 3-оконный сценарий.
Перед более глубоким копанием смотрите [`memory-bank/currentState.md`](../memory-bank/currentState.md)
(текущее состояние архитектуры) и [`docs/architecture/roadmap.md`](architecture/roadmap.md).

## Предусловия
- Docker Desktop с Compose v2.
- .NET 9 SDK — для локального запуска **эмулятора устройств** (он намеренно не в docker, это инструмент разработчика).
- Опционально: Zigbee USB-стик или сетевой координатор. Без него контейнер `zigbee2mqtt` просто ждёт координатор (топология 13), остальное работает.

## 1. `.env`
В корне репозитория:

```env
RABBITMQ_DEFAULT_USER=user
RABBITMQ_DEFAULT_PASS=user
# Учётка MQTT для устройств (см. §1a). Пусто — устройства ходят под учёткой шины выше.
MQTT_DEVICE_USER=domovoy-devices
MQTT_DEVICE_PASSWORD=<длинный случайный пароль>
# Zigbee настраивать не нужно (см. §2b): стик определяется сам. Необязательно — путь, который считается уже
# подтверждённым, пока на странице «Zigbee» ничего не выбрано.
# ZIGBEE_DEVICE_PATH=/dev/serial/by-id/usb-...
```

Адрес брокера и учётку Zigbee2MQTT берёт из compose (переменные `ZIGBEE2MQTT_CONFIG_MQTT_*`), они
перекрывают `mqtt.server`/`mqtt.user`/`mqtt.password` в
[`data/zigbee2mqtt/configuration.yaml`](../data/zigbee2mqtt/configuration.yaml) — синхронизировать их руками больше
не нужно.

## 1a. Учётка MQTT для устройств

MQTT 1883 открыт в домашнюю сеть: в него ходят Zigbee2MQTT, Shelly, платы ESPHome и сам connectivity-service.
Раньше все они входили под учёткой администратора шины (`RABBITMQ_DEFAULT_USER`), которой доступны все очереди
и консоль RabbitMQ. С топологии v12 у устройств своя учётка: `MQTT_DEVICE_USER` / `MQTT_DEVICE_PASSWORD`. Её
создаёт одноразовый сервис `rabbitmq-device-user` при каждом `docker compose up` (меняется пароль в `.env` —
меняется и в брокере). Права — только MQTT: обменник `amq.topic` и очереди подписок `mqtt-subscription-*`, без
консоли управления и очередей шины. Учётки плагинов (`plugin-<id>`) создаёт супервизор плагинов, эта им не
нужна.

**Перенос установки, где устройства настроены на учётку администратора:**

1. Задать в `.env` обе переменные: имя (например `domovoy-devices`; не совпадает с `RABBITMQ_DEFAULT_USER`, не
   начинается с `plugin-`) и длинный случайный пароль (`openssl rand -base64 24`).
2. `docker compose up -d`. В журнале `docker compose logs rabbitmq-device-user` — строка «MQTT device account …
   is ready». connectivity-service и Zigbee2MQTT переподключаются под новой учёткой сами.
3. Перенастроить устройства на новую учётку: Shelly — Settings → MQTT
   ([`shelly_setup_ru.md`](shelly_setup_ru.md)); платы ESPHome — `mqtt: username/password` в YAML и прошивка по
   OTA ([`esphome_setup_ru.md`](esphome_setup_ru.md)); платы на Domovoy Native — логин и пароль MQTT в скетче.
   До перенастройки они продолжают работать под учёткой администратора.
4. Когда все устройства перенесены, сменить `RABBITMQ_DEFAULT_PASS` — тогда старый пароль, записанный в
   устройствах, перестанет открывать шину. ⚠️ RabbitMQ берёт пароль администратора из окружения только при
   создании своего каталога данных: на работающей установке пароль меняют в самом брокере
   (`docker exec rabbitmq rabbitmqctl change_password <пользователь> <пароль>`) и в `.env`, затем
   `docker compose up -d`.

Если задана только одна из двух переменных или имя совпадает с администратором, `rabbitmq-device-user`
завершается с ошибкой, и connectivity-service не стартует — это сделано намеренно, чтобы ошибка была видна.

## 2. Запуск стека (без Zigbee)

```powershell
docker compose up -d rabbitmq mongodb prometheus db-gateway api-gateway connectivity-service webui
```

Состояние:

```powershell
docker compose ps
docker compose logs -f connectivity-service db-gateway api-gateway
```

**Поиск плат ESPHome в сети (`lan-discovery`, топология 15).** Сервис слушает mDNS домашней сети и сообщает
connectivity-service, где платы родного API. mDNS не проходит docker-мост, поэтому на сервере (Linux) он в сети
хоста (`network_mode: host`), портов не открывает, к шине ходит по адресу, где хост публикует AMQP
(`DOMOVOY_INTERNAL_BIND`, по умолчанию 127.0.0.1). В Docker Desktop (override) он делит сеть с `rabbitmq`,
запускается и ничего не находит — платы там добавляются по адресу. Журнал: `docker compose logs -f lan-discovery`
(строки «_esphomelib._tcp <имя> at <адрес>:<порт>» и «… left»). Чувствительность — `LANDISCOVERY__QUERYINTERVAL`
(по умолчанию 15 с) и `LANDISCOVERY__MISSEDQUERIESTOLEAVE` (4): плата, не ответившая на столько опросов подряд,
считается ушедшей.

**Обратный звонок плат ESPHome (топология 16).** connectivity-service слушает 6054
(`${ESPHOME_API_DIALBACK_BIND:-0.0.0.0}:6054` в compose): платы с `api: outgoing_connection:` звонят сюда сами. В
журнале connectivity-service — «ESPHome API dial-back: listening on 6054», «board … called in from …» и
«dial-back … not taken (…)» для незнакомых плат. Порт занят — ошибка в журнале, платы просто не просят звонить.
Выключить — `ESPHOMEAPI__DIALBACKPORT=0`.

## 2b. Запуск с Zigbee USB-стиком (Windows + WSL2)

Контейнер `zigbee2mqtt` (образ `domovoy-zigbee2mqtt`, топология 13) идёт всегда, без профиля: внутри —
запускатель, который раз в 2 с смотрит последовательные USB-порты хоста (sysfs), сам заводит их узлы в `/dev`
контейнера и запускает Zigbee2MQTT, когда найден координатор:

- стик, опознанный по отпечатку (ConBee, Sonoff ZBDongle-E/P, SkyConnect, SLZB и т.п.), запускается сам;
- стик на распространённом USB-UART чипе (CP210x, CH340/CH9102, FTDI) — после подтверждения на странице «Zigbee»
  (там же выбирается тип адаптера): такие же чипы стоят на платах ESP32;
- сетевой координатор (`tcp://адрес:порт`) — кнопкой «Сетевой координатор…» на «Zigbee» или в «Настройках».

Выбор запоминается в `data/zigbee2mqtt/domovoy-adapter.json` (по модели и серийному номеру, не по `ttyUSBn`).
Вынули стик — Zigbee2MQTT останавливается, устройства помечаются «Zigbee-стик отключён»; вставили обратно —
запускается снова, пересоздавать контейнер не нужно. Пункт меню «Zigbee» появляется, когда координатор найден или
выбран. Контейнер не `privileged` и без `devices:`: разрешены только классы ttyUSB/ttyACM
(`device_cgroup_rules`). Состояние запускателя — в `docker compose logs zigbee2mqtt` (строки `[launcher]`).

На Windows Docker Desktop не видит USB-устройства хоста напрямую — стик нужно пробросить в WSL2 через
[**usbipd-win**](https://github.com/dorssel/usbipd-win/releases). После `usbipd attach` стик появляется в
контейнере за пару секунд, порядок «сначала attach, потом up» больше не важен.

### Один раз
1. Установите `usbipd-win` (релиз с GitHub или `winget install usbipd`).
2. Подключите стик и узнайте его `BUSID`:
   ```powershell
   usbipd list
   ```
   Найдите свою плату (напр. `Sonoff Zigbee 3.0 USB Dongle Plus`); запомните `BUSID` формата `X-Y` (на моей машине — `2-2`).
3. Разрешите проброс этого устройства (один раз, от **администратора**):
   ```powershell
   usbipd bind --busid 2-2
   ```

### После каждой перезагрузки / переподключения стика
Привязка `bind` сохраняется, а сам `attach` к WSL — нет:

```powershell
usbipd attach --wsl --busid 2-2
```

Проверка из WSL/контейнера: `ls /dev/ttyUSB*` — должен появиться `/dev/ttyUSB0`.

### Готовые скрипты в корне репозитория
- [`pre-startup.ps1`](../pre-startup.ps1) — выполняет `usbipd attach --wsl --busid 2-2`. **Если у вас другой `BUSID` — поправьте файл.**
- [`start-domovoy.bat`](../start-domovoy.bat) — обёртка: сначала `pre-startup.ps1`, потом `docker-compose up -d`.

Запуск одной командой:

```powershell
.\start-domovoy.bat
# либо вручную:
pwsh .\pre-startup.ps1
docker compose up -d
```

### Z2M-конфиг ([`data/zigbee2mqtt/configuration.yaml`](../data/zigbee2mqtt/configuration.yaml))
- `serial.port` и `serial.adapter` задаёт запускатель (выбранный порт и тип адаптера), `mqtt.server`, `mqtt.user`,
  `mqtt.password` — compose (`ZIGBEE2MQTT_CONFIG_*`): брокер — `mqtt://rabbitmq:1883`, учётка —
  `MQTT_DEVICE_USER`/`MQTT_DEVICE_PASSWORD` (или учётка шины, пока они пусты). Zigbee2MQTT записывает эти значения
  в файл при старте — правка руками будет перезаписана.
- При смене `channel` / `pan_id` / `network_key` существующие Zigbee-устройства придётся перепаривать.

Z2M frontend: http://localhost:8081 — только с самого хоста (своего входа у фронтенда нет). С другой машины —
через SSH-туннель (`ssh -L 8081:127.0.0.1:8081 <сервер>`) или на время `DOMOVOY_INTERNAL_BIND=0.0.0.0`.

## 3. Эмулятор (локально, не в docker)

```powershell
cd src\Tools\Domovoy.DeviceEmulator
dotnet run
```

Эмулятор:
- читает `VirtualHome.json` (4 виртуальных устройства: свет, климат-сенсор, датчик движения, реле);
- подключается к RabbitMQ MQTT через **localhost:1883** (порт проброшен из контейнера);
- поднимает встроенный веб-UI на **http://localhost:5080**;
- говорит на Domovoy Native v1: announce каждого устройства (capabilities + state) + приём `/set` от сервера.

## 4. Три окна

| Окно | Что | URL / источник |
|---|---|---|
| 1 — UI сервера | список capability-устройств, контролы по capability, live по SignalR | http://localhost (`/devices`) |
| 2 — UI эмулятора | сенсорные значения (ползунки), состояние актуаторов, лог MQTT | http://localhost:5080 |
| 3 — Логи | сквозная диагностика | консоль `dotnet run` + `docker compose logs -f connectivity-service api-gateway db-gateway` |

## 5. Прогон сценария

**A. Управление с UI сервера → реакция в эмуляторе.**
1. На `/devices` дождитесь появления `Living Room Light` и `Garage Relay` (5–10 сек после старта эмулятора).
2. Переключите `on_off`, подвиньте `brightness` (0–100 %).
3. В UI эмулятора и логах видна команда (`DeviceCommandV1` → `Codec.Encode` → MQTT `/set`) и обновлённое состояние.

**B. Изменение датчика в эмуляторе → реакция в UI сервера.**
1. На `/devices` найдите `Kitchen Climate`.
2. В UI эмулятора подвиньте `temperature`/`humidity`/`co2`.
3. Значение в UI сервера обновится по SignalR (без F5).

**C. Сенсор присутствия.**
1. В UI эмулятора у `Hallway Motion` переключите `occupancy`.
2. В UI сервера значение обновится; в логах виден полный путь `state report → CapabilityDeviceManager → DeviceStateUpdatedEvent → EventRelayService → SignalR + EventInterceptor → Mongo`.

## 6. Полезные URL

| Сервис | URL |
|---|---|
| WebUI | http://localhost |
| ApiGateway (Swagger) | http://localhost:5000/swagger |
| DbGateway (OpenAPI) | http://localhost:5001/openapi |
| `GET /api/capability-devices` (прокси → DbGateway) | http://localhost:5000/api/capability-devices |
| SignalR hub | ws://localhost:5000/hub/devices |
| RabbitMQ Management | http://localhost:15672 (user/pass из `.env`) |
| MongoDB | mongodb://localhost:27017/domovoy |
| Prometheus | http://localhost:9090 (только с хоста) |
| Mongo exporter | http://localhost:9216/metrics (только с хоста) |
| Zigbee2MQTT UI | http://localhost:8081 (профиль `zigbee`, только с хоста) |
| Эмулятор UI | http://localhost:5080 |

## 7. Полезные команды

```powershell
# логи нужных сервисов
docker compose logs -f api-gateway connectivity-service db-gateway

# пересборка одного сервиса после правки кода
docker compose up -d --build api-gateway

# остановка
docker compose down

# полная очистка (включая volume'ы Mongo/RabbitMQ/Prometheus)
docker compose down -v

# Mongo: посмотреть коллекцию capability-устройств
docker compose exec mongodb mongosh domovoy --eval "db.capability_devices.find().pretty()"
```

## 8. Траблшутинг

- **«Zigbee-стик не подключён», хотя стик вставлен** —
  - стик не проброшен в WSL: выполните `usbipd attach --wsl --busid <X-Y>` или запустите `.\start-domovoy.bat` (см. §2b);
    проверка — `docker run --rm alpine ls /sys/class/tty | grep -E "USB|ACM"`;
  - `usbipd list` показывает «Not shared» — единожды `usbipd bind --busid <X-Y>` от админа;
  - стик пропал после ребута — это нормально, `attach` нужно повторять (или каждый раз запускать `start-domovoy.bat`);
  - Z2M пишет MQTT auth error — проверьте `docker compose logs rabbitmq-device-user` и пару
    `MQTT_DEVICE_USER`/`MQTT_DEVICE_PASSWORD` в `.env` (см. §1a).
- **Координатор «не запустился»** — текст ошибки Zigbee2MQTT на карточке координатора; частая причина — неверный
  тип адаптера у стика на общем чипе: выберите другой и нажмите «Использовать». Повтор идёт сам (пауза 5 → 60 с).
- **Эмулятор не подключается к MQTT** — `docker compose ps rabbitmq` (поднят?), порт 1883 не занят локальным брокером, в `VirtualHome.json` `mqtt_broker: "localhost:1883"`.
- **На `/devices` пусто** — устройства появляются после announce от адаптера: эмулятор → `DomovoyNativeAdapter` → `Envelope<DeviceDiscoveredV1>` → `EventInterceptor` → `capability_devices`. Подождите 5–10 сек, затем `Refresh`.
- **Команды не доходят** — проверьте `api-gateway` (публикует `DeviceCommandV1`), `connectivity-service` (адаптер фильтрует «свои» по deterministic id, кодирует и шлёт MQTT).
- **WebUI не цепляет SignalR** — `VITE_API_BASE_URL` баковался во время сборки в `http://localhost:5000` (значение по умолчанию), что соответствует проброшенному порту ApiGateway. Если меняли — пересоберите `webui`.
- **Свежий старт после поломанного состояния** — `docker compose down -v` + перезапуск.
- **Житель или настенная панель получает «недостаточно прав»** — шлюз проверяет права и доступ по зонам
  ([права в шлюзе](mobile_app_remote_access_ru.md#права-в-шлюзе)). Учётка `kiosk` для доступа — гость: в зоне
  должны быть разрешены гости («Зоны» → «Кто может управлять»). Замки, ворота и охрану из приложения открывает
  только хозяин.
- **После обновления в RabbitMQ остались лишние очереди и обменник** — шина v7 перенесла управление мостом Zigbee
  с обменника `zigbee.bridge` на `domovoy.zigbee`, а automation-service свёл пять очередей команд виртуальных
  устройств в одну (`automation-device-commands`). Старые очереди без потребителя удаляются сами, а их пустые
  `*.dlq` и обменник `zigbee.bridge` остаются (как и очередь `zigbee.bridge.commands.queue`, если её объявила старая версия как постоянную). Они безвредны; убрать —
  в RabbitMQ Management (`http://localhost:15672`) или
  `docker compose exec rabbitmq rabbitmqctl delete_queue <имя>`.
