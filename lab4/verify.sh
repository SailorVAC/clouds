#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

case "${1:-}" in
  manual)
    docker ps --filter 'name=^/vnc-[ab]$'
    stop_b=(docker stop vnc-b)
    start_b=(docker start vnc-b)
    ;;
  compose)
    docker compose ps
    stop_b=(docker compose stop b)
    start_b=(docker compose start b)
    ;;
  *)
    echo 'Usage: bash verify.sh manual|compose' >&2
    exit 2
    ;;
esac

url_a=http://127.0.0.1:18084/
url_b=http://127.0.0.1:18085/
expected_a=$(cat site-a/index.html)
expected_b=$(cat site-b/index.html)

expect_body() {
  local expected=$1 actual
  shift
  actual=$("$@")
  if [[ $actual != "$expected" ]]; then
    printf 'Expected %q, got %q\n' "$expected" "$actual" >&2
    return 1
  fi
  printf '%s\n' "$actual"
}

fetch() {
  curl --fail --silent --show-error --max-time 2 --retry 5 --retry-connrefused --retry-delay 1 "$1"
}

container_a_state() {
  docker inspect -f '{{.Id}} {{.State.Running}} {{.State.StartedAt}}' vnc-a
}

check_services() {
  expect_body "$expected_a" fetch "$url_a"
  expect_body "$expected_b" fetch "$url_b"
  expect_body "$expected_b" docker exec vnc-a wget -T 2 -qO- http://vnc-b/
}

check_services
a_before=$(container_a_state)

# Restore B even if any of the assertions while it is stopped fail.
trap '"${start_b[@]}" >/dev/null' EXIT
"${stop_b[@]}" >/dev/null
if curl --fail --silent --max-time 2 "$url_b" >/dev/null; then
  echo 'Service B still responds after stop.' >&2
  exit 1
fi
expect_body "$expected_a" fetch "$url_a"
echo 'B stopped, A still responds.'

"${start_b[@]}" >/dev/null
trap - EXIT
check_services
if [[ $(container_a_state) != "$a_before" ]]; then
  echo 'Container A was restarted or replaced.' >&2
  exit 1
fi
echo 'B restarted, A was not restarted.'
