# Лабораторная работа № 4. Виртуализация и контейнеры

В Ubuntu Server 24.04 LTS под VirtualBox запускаются два контейнера Nginx с идентификатором `sudilovskiy-7`.

| Контейнер | Адрес внутри виртуальной машины | Страница |
|---|---|---|
| `vnc-a` | `http://127.0.0.1:18084/` | `site-a/index.html` |
| `vnc-b` | `http://127.0.0.1:18085/` | `site-b/index.html` |

## Подготовка виртуальной машины

Выделите Ubuntu Server 24.04 LTS в VirtualBox 2 виртуальных процессора, 2 ГБ оперативной памяти и диск 20 ГБ. Для сети достаточно NAT. Все дальнейшие команды выполняются в терминале Ubuntu, пробрасывать HTTP-порты VirtualBox не нужно.

```bash
sudo apt-get update
sudo apt-get install -y docker.io docker-compose-v2 git curl
sudo systemctl enable --now docker
sudo docker compose version
sudo docker run --rm hello-world

git clone https://github.com/SailorVAC/clouds.git
cd clouds/lab4
```

## 1. Ручной запуск

```bash
sudo docker network create vnc-net
sudo docker run -d --name vnc-a --network vnc-net \
  --publish 127.0.0.1:18084:80 \
  --mount "type=bind,source=$PWD/site-a,target=/usr/share/nginx/html,readonly" \
  nginx:alpine
sudo docker run -d --name vnc-b --network vnc-net \
  --publish 127.0.0.1:18085:80 \
  --mount "type=bind,source=$PWD/site-b,target=/usr/share/nginx/html,readonly" \
  nginx:alpine

sudo bash verify.sh manual
```

## 2. Переход на Docker Compose

Удалите оба контейнера ручного запуска. Файлы страниц и сеть сохраняются. Compose подключит контейнеры к уже созданной сети `vnc-net` через `external: true`.

```bash
sudo docker stop vnc-a vnc-b
sudo docker rm vnc-a vnc-b
sudo docker compose config --quiet
sudo docker compose up -d
sudo bash verify.sh compose
```

## Демонстрация

Скрипт проверяет страницы снаружи контейнеров, запрос из A к B по имени и повторный запуск B. Пока B остановлен, скрипт проверяет, что его порт недоступен, а A отвечает и сохраняет время запуска. В конце оба контейнера работают.

Базовые запросы для демонстрации вручную:

```bash
sudo docker compose ps
curl -fsS http://127.0.0.1:18084/
curl -fsS http://127.0.0.1:18085/
sudo docker exec vnc-a wget -qO- http://vnc-b/
```

Nginx читает страницы из каталогов, подключённых через bind mount. Изменения `index.html` в Ubuntu видны без пересоздания контейнера. Для остановки системы после защиты используйте `sudo docker compose down`.
