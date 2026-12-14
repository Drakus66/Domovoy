# Подключение плат ESPHome (ESP32/ESP8266) — Эпик 2J

Domovoy обнаруживает и управляет платами ESP32/ESP8266 с прошивкой [ESPHome](https://esphome.io)
через **MQTT** по протоколу Home Assistant MQTT Discovery. Свою прошивку писать не нужно — адаптер
[`EspHomeMqttAdapter`](../src/Services/Domovoy.Connectivity/Adapters/EspHomeMqttAdapter.cs) поднимает
устройство по общему capability-пути: оно появляется на `/devices`, копит историю/телеметрию,
участвует в правилах, блоках и ML — как любое другое устройство.

> Альтернатива: прошить плату нативным `DomovoyClient` (ESP32 Arduino-совместим) — тогда работает
> путь `DomovoyNativeAdapter` **без изменений на сервере**. См. `docs/architecture/roadmap.md`.
>
> Какую плату и датчики покупать — см. [рекомендуемые устройства](recommended_devices_ru.md)
> (платы ESP32 с Ethernet+PoE, датчики CO₂).

## Что нужно

- Тот же брокер, что и у всего стека — **MQTT-плагин RabbitMQ** (порт 1883). Логин/пароль — учётка устройств
  `MQTT_DEVICE_USER` / `MQTT_DEVICE_PASSWORD` из `.env` (пока она не заведена — учётка шины
  `RABBITMQ_DEFAULT_USER` / `RABBITMQ_DEFAULT_PASS`; перенос — [runbook, §1a](runbook.md#1a-учётка-mqtt-для-устройств)).
- ESPHome с включённым компонентом `mqtt:` и `discovery: true`.
- Сборщик прошивок — свой или тот, что поставляется с Домовым (раздел ниже).

## Сборщик прошивок на сервере

С Домовым поставляется сборщик прошивок ESPHome (Device Builder) — сервис `esphome` профиля compose
`esphome`, по умолчанию выключенный. Это родной интерфейс ESPHome без изменений: в нём пишут YAML плат,
собирают прошивки и обновляют платы по сети (OTA). Первую прошивку по USB делают скачанным из сборщика
файлом через ESPHome Web: браузер даёт доступ к USB только по HTTPS или с `localhost`.

**Включение** (в `.env` установки): добавить профиль `COMPOSE_PROFILES=esphome` (несколько — через
запятую, например `assistant,esphome`), затем `docker compose up -d`.

**Вход — только через Домового.** Сборщик открывается из `/settings` → «Прошивки ESPHome» → «Открыть
сборщик», по адресу `http://<адрес сервера>/esphome/`, и только хозяину (право `system.admin`). Отдельного
логина у сборщика нет:

- сам сборщик не слушает ни одного сетевого порта — его интерфейс на Unix-сокете в томе `esphome_socket`,
  до которого есть только nginx веб-интерфейса Домового;
- кнопка «Открыть сборщик» выдаёт хозяину пропуск — HttpOnly-куку на путь `/esphome` сроком 12 часов;
  nginx на каждый запрос спрашивает api-gateway, годен ли пропуск и есть ли у его владельца
  `system.admin` сейчас (снятие роли действует в пределах 30 секунд);
- без пропуска (закладка, старая вкладка, выход из Домового, не хозяин) `/esphome/` возвращает на
  страницу настроек.

Через внешний вход Домового (HTTPS) сборщик не открывается намеренно — только из дома.

**Сеть.** На сервере сборщик работает в сети хоста: так он видит платы по mDNS и прошивает их по OTA.
Из портов у него остаётся только 6055 — канал удалённой сборки между сопряжёнными сборщиками
(зашифрован). Он открыт на адресе `ESPHOME_REMOTE_BUILD_BIND`, по умолчанию `127.0.0.1` — только сам
сервер; чтобы собирать прошивки на другом компьютере, укажите адрес сервера в домашней сети.
В среде разработки (`docker-compose.override.yml`) сборщик работает в обычной сети Docker и открывается
так же, через `http://localhost/esphome/`; платы по mDNS оттуда не видны.

**Где что лежит:**

- `./data/esphome` — YAML плат, `secrets.yaml`, ключи и история версий сборщика. Входит в бэкап Домового
  (секция `esphome/`, восстанавливается на место) — вместе с секретами в открытом виде, см.
  [бэкап и восстановление](backup_restore_ru.md).
- тома `esphome_cache` (тулчейны ESP-IDF и PlatformIO) и `esphome_build` (сборки) — в бэкап не входят,
  первая сборка заново скачивает тулчейны (около 2 ГБ для ESP32) и идёт заметно дольше обычного.

Каталог плат из Home Assistant переносится копированием содержимого его папки `esphome` в
`./data/esphome`: права на файлы сборщик получит при следующем `docker compose up -d`.

## Конвенция топиков

Адаптер статически слушает `homeassistant/#` (discovery) и `domovoy/esphome/#` (состояние/команды).
Задайте `topic_prefix: domovoy/esphome/<имя-платы>`, чтобы всё попало под эту конвенцию. Топики за её
пределами тоже работают — они выучиваются из discovery и подписываются динамически.

## Пример `board.yaml`

```yaml
esphome:
  name: esp1

esp32:
  board: esp32dev

# Тот же брокер, что и весь стек (MQTT-плагин RabbitMQ)
mqtt:
  broker: 192.168.1.10        # адрес RabbitMQ
  port: 1883
  username: domovoy-devices   # MQTT_DEVICE_USER из .env
  password: !secret mqtt_password
  topic_prefix: domovoy/esphome/esp1
  discovery: true             # публикует retained-конфиги в homeassistant/…

# Датчик температуры → capability `temperature`
sensor:
  - platform: dht
    pin: GPIO4
    temperature:
      name: "Living Temp"
      device_class: temperature
    humidity:
      name: "Living Humidity"
      device_class: humidity

# Реле → capability `on_off` (исполняет команды)
switch:
  - platform: gpio
    pin: GPIO5
    name: "Relay"

# Числовая уставка → writable numeric (temp → temperature_setpoint)
number:
  - platform: template
    name: "Target Temp"
    device_class: temperature
    min_value: 5
    max_value: 30
    step: 0.5
    optimistic: true
```

После прошивки (OTA/USB) плата сама опубликует discovery — устройство появится на `/devices`.
Архетип назначит классификатор 2D по набору capability + `adapterSource=EspHome`. Падение платы
(Last-Will на `<prefix>/status`) переводит её сущности в offline.

## Версия прошивки и адрес платы

С `discover_ip: true` (по умолчанию в `mqtt:`) плата отвечает на запрос в `esphome/discover` — и сама шлёт
ответ при подключении — в `esphome/discover/<имя>`: адрес, MAC, версию ESPHome, чип и плату, а при
заданном `esphome: project:` — версию проекта. Адаптер просит ответить при каждом подключении к брокеру и
ведёт по ответам инвентарь прошивок (Эпик 4O Ф1): «Настройки → Прошивки устройств» и «Техническая
информация» в карточке устройства. Сборщик для этого не нужен. Если в `mqtt:` стоит `discover_ip: false`,
плата всё равно попадёт в инвентарь — по версии из блока устройства в discovery (`sw`), но без адреса,
чипа и платы.

Если на плате есть компонент `update` (HA update entity), его установленная и доступная версии тоже идут
в инвентарь: доступная показывается стрелкой рядом с текущей («1.4.0 → 1.5.0»).

## Другие прошивки с HA MQTT Discovery

Адаптер принимает discovery-конфиги любого издателя, не только ESPHome. Источник устройства
(`adapterSource`) определяется по самому конфигу:

| Признак в конфиге | Источник |
|---|---|
| блок `origin` (`o`) с именем `ESPHome` | `EspHome` |
| блок `origin` с другим именем | имя издателя без пробелов и знаков (`Some Firmware` → `SomeFirmware`) |
| производитель устройства `OMG_community` | `OpenMQTTGateway` |
| `sw` вида `1.4.0 (ESPHome 2026.10.2)`, или MAC платы в `connections` = её идентификатор при производителе-чипе (Espressif, Raspberry Pi, Beken, Realtek) | `EspHome` |
| устройство за шлюзом (`via_device`) | источник шлюза — датчики BLE за OpenMQTTGateway получают `OpenMQTTGateway` |
| ничего из этого | `MqttDiscovery` |

Если у устройства другой издатель и подходящего признака нет, оно работает как обычно, просто с
источником `MqttDiscovery`. Прошивки таких плат попадают в инвентарь как `mqtt:<идентификатор>`; способ
обновления — «по воздуху», когда у платы есть устанавливаемый компонент `update`, иначе «неизвестно».

**Zigbee2MQTT.** Если в Zigbee2MQTT включена интеграция с Home Assistant, он публикует свои устройства и в
`homeassistant/…`. Адаптер их пропускает (по `origin` `Zigbee2MQTT` или идентификатору `zigbee2mqtt_…`):
эти устройства уже ведёт адаптер Zigbee2MQTT, и второго экземпляра не появится. Устройства-дубли,
созданные такой интеграцией до этого изменения, остаются в списке устройств офлайн — их можно удалить.

**Формат конфигов.** Поддерживаются сокращённые ключи HA, базовый топик `~` (подставляется в начало или
конец любого `*_topic`) и групповое discovery одним сообщением на устройство —
`homeassistant/device/<id>/config` с картой компонентов `cmps`, где у каждого платформа в `p`. Компонент
с одним `p` означает «удалить» и пропускается. Топики с `+` (так OpenMQTTGateway пишет состояние датчиков
за шлюзом) работают как фильтры MQTT.

**`value_template`.** Разбирается частый случай — выбор поля из JSON: `{{ value_json.tempc }}`,
`{{ value_json['a'].b }}`, `{{ value_json.list[0] }}`; фильтры после `|` не применяются. Так
OpenMQTTGateway шлёт все показания датчика BLE одним JSON, а каждая сущность берёт своё поле. Сообщение
без этого поля пропускается. Сложные шаблоны (условия, арифметика) не вычисляются — значение берётся
из сообщения как есть.

## Поддерживаемые компоненты

`sensor` (temperature/humidity/carbon_dioxide/illuminance/power/energy/battery по `device_class`),
`binary_sensor` (motion/occupancy/presence → `occupancy`; door/window → `contact`), `switch`, `light`
(on/off + brightness, обе схемы — по топикам и JSON), `cover` (on/off + `position`), `climate`
(уставка, текущая температура, `hvac_mode`), `fan` (on/off + `fan_speed`), `number`, `select`, `lock`,
`valve` (с `reports_position` — открытие 0–100 % в capability `valve`, без него — `on_off`), `button`
(действие, шлёт `payload_press`), `event` (перечисление из `event_types`, только чтение), `text`
(текст, записываемый при `command_topic`), `update` (не capability — версии прошивки идут в инвентарь).
Неизвестные величины получают кастомный capability id из `object_id`.

**Пока не поддержано:** цвет и цветовая температура света, `text_sensor`, `siren`, `camera`, `image`.

## Известное ограничение

RabbitMQ MQTT не доставляет retained-сообщения на wildcard-подписки, поэтому после рестарта сервиса
`Connectivity` retained-конфиги discovery могут не прийти сразу. ESPHome переопубликовывает discovery на
своём реконнекте (и шлёт birth-сообщение), так что устройство восстановится; команды на уже известные
топики работают в любом случае.
