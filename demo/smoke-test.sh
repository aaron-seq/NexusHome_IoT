#!/usr/bin/env bash
# Follows the README on a clean clone, as somebody new would, and leaves the demo running. For CI.
set -euo pipefail

work=$(mktemp -d)
url=http://127.0.0.1:5080

fail() { echo "::error::$*"; exit 1; }
wait_for() {
  local seconds=$1 what=$2 end=$((SECONDS + $1))
  shift 2
  until "$@"; do
    [ "$SECONDS" -lt "$end" ] || fail "Not within $seconds seconds: $what"
    sleep 1
  done
}
compose() { docker compose -f demo/compose.yml "$@"; }
api() { curl -fsS -H "Authorization: Bearer $token" "$url/api/$1" "${@:2}"; }

is_ready() {
  kill -0 $! || fail "The command ended: $(tail -n 30 "$work/demo.log")"
  curl -fsS "$url/health/ready" > /dev/null 2>&1
}
sign_in() {
  wait_for 300 "the API is ready" is_ready
  cut -d= -f2 demo/secrets.env | sed 's/^/::add-mask::/'
  local password
  password=$(sed -n 's/^InitialAdmin__Password=//p' demo/secrets.env)
  token=$(jq -n --arg password "$password" '{username: "demo", $password}' \
    | curl -fsS "$url/api/v1/Auth/login" --json @- | jq -r .token)
  echo "::add-mask::$token"
  wait_for 30 "the terminal shows the password" grep -qF "$password" "$work/demo.log"
}

# Windows line endings and a space in the path, because a clone on Windows often has both.
git clone --quiet --config core.autocrlf=true "$(git rev-parse --show-toplevel)" "$work/clean clone"
cd "$work/clean clone"
[ "$(git ls-files --eol demo/compose.yml demo/smoke-test.sh | awk '{print $2}' | xargs)" = "w/crlf w/lf" ] \
  || fail "$(git ls-files --eol demo)"
command=$(grep -m 1 '^docker compose .*demo' README.md | tr -d '\r') || fail "The README has no command for the demo"

echo "== $command"
started=$SECONDS
bash -c "$command" > "$work/demo.log" 2>&1 &
sign_in

three_devices_change() {
  # Zero is what a device shows before its first report.
  api Device | jq -r '.[] | select(.powerConsumption > 0) | "\(.deviceId) \(.powerConsumption)"' >> "$work/values"
  [ "$(sort -u "$work/values" | cut -d' ' -f1 | uniq -d | wc -l)" -ge 3 ]
}
wait_for 120 "three devices with changing values" three_devices_change
total=$((SECONDS - started))
built=$(date -d "$(docker inspect -f '{{.Created}}' "$(compose ps -q broker)")" +%s)
sort -u "$work/values"
echo "Three devices with changing values after $total s, of which $(($(date +%s) - built)) s with the images built" \
  | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
[ "$total" -le 120 ] || fail "That took more than 120 s"
api Device | jq -e 'length == 5 and all(.location)' > /dev/null || fail "Not five devices that each have a room"

echo "== The values arrived over MQTT"
readings() { api Device/demo-fridge/energy | jq length; }
more_readings_than() { [ "$(readings)" -gt "$1" ]; }
shows() { api Device/demo-heat-pump | jq -e --argjson sent "$1" '.powerConsumption == $sent.powerConsumption' > /dev/null; }
sent=$(compose exec -T broker sh -c '. /secrets/secrets.env
  mosquitto_sub -u api -P "$MqttBroker__Password" -t nexushome/devices/demo-heat-pump/telemetry -C 1 -W 20')
echo "The broker passed on $sent"
wait_for 4 "the API shows what the broker passed on" shows "$sent"
before=$(readings)
wait_for 20 "the fridge has more readings than $before" more_readings_than "$before"
echo "Readings of the fridge: $before, then $(readings)"

echo "== The energy has a cost, on days of a time zone by the name that Chrome gives it"
# Only the image is sure to know old names, so no other test uses one.
api "Energy/cost?timeZone=Asia/Calcutta" | tee "$work/cost" \
  | jq -e '.currency == "EUR" and .pricePerKwh == 0.3 and .totalCost > 0' > /dev/null || fail "$(cat "$work/cost")"

echo "== A device obeys a command"
lamp_uses() { api Device/demo-lamp | jq -e ".powerConsumption $1" > /dev/null; }
api Device/demo-lamp/toggle -X POST | jq -r .message
wait_for 15 "the lamp uses nothing" lamp_uses "== 0"
api Device/demo-lamp/toggle -X POST | jq -r .message
wait_for 15 "the lamp uses power again" lamp_uses "> 0"

echo "== Only this computer can connect, and only to the API"
ports=$(docker inspect $(compose ps -q) | jq -r '.[].NetworkSettings.Ports[]? | .[]? | "\(.HostIp):\(.HostPort)"')
[ "$ports" = 127.0.0.1:5080 ] || fail "Published ports: $ports"
if curl -s --max-time 3 "http://$(hostname -I | cut -d' ' -f1):5080" > /dev/null; then fail "The network can connect"; fi

echo "== Secrets stay private and nothing else is written"
[ "$(stat -c '%a %U' demo/secrets.env)" = "600 $(id -un)" ] || fail "$(ls -l demo/secrets.env)"
[ -z "$(git status --porcelain)" ] || fail "$(git status --porcelain)"
[ -z "$(docker volume ls -q | grep -v '^nexushome-demo_')" ] || fail "$(docker volume ls)"

echo "== A device goes quiet and the washing machine finishes"
has_alerts() { api v1/Alerts | jq -e '[.items[].type] | index("DeviceOffline") and index("PowerRule")' > /dev/null; }
wait_for 300 "an offline alert and a power rule alert" has_alerts
api v1/Alerts | jq -r '.items[] | "\(.createdAt) \(.message)"'

echo "== Nothing changes without the simulator"
compose pause simulator
sleep 2
state() { readings; api Device | jq -c 'map([.deviceId, .powerConsumption]) | sort'; }
before=$(state)
sleep 15
[ "$(state)" = "$before" ] || fail "Values changed"
compose unpause simulator

# The first command still runs in the background, and a signal ends it like Ctrl+C.
echo "== The same command from PowerShell, after Ctrl+C and beside the .env of another installation"
count=$(readings)
kill $!
nothing_runs() { [ -z "$(docker ps -q)" ]; }
wait_for 60 "everything stopped" nothing_runs
cp .env.example .env
mv demo/secrets.env "$work/first.env"
pwsh -NoProfile -Command "$command" > "$work/demo.log" 2>&1 &
sign_in
[ "$(readings)" -ge "$count" ] || fail "Readings were lost"
wait_for 60 "new readings" more_readings_than "$count"
cmp .env .env.example
cmp demo/secrets.env "$work/first.env"
[ "$(api Device | jq length) $(api Automation/rules | jq length)" = "5 1" ] || fail "Devices or rules appeared twice"
echo "Readings of the fridge: $count, then $(readings)"

echo "== No secret is in an image, a container's settings or a log"
no_secret_in() {
  "${@:2}" > "$work/searched" 2>&1 || fail "Could not read $1"
  if LC_ALL=C grep -aqFf "$work/secrets" "$work/searched"; then fail "A secret is in $1"; fi
}
cut -d= -f2 demo/secrets.env > "$work/secrets"
if (no_secret_in "a file with secrets" cat demo/secrets.env) > /dev/null; then fail "This check finds nothing"; fi
docker build --quiet --target build --tag demo-build . > /dev/null # It copies the whole folder.
for image in nexushome-demo-api nexushome-demo-simulator demo-build; do
  no_secret_in "the history of $image" docker image history --no-trunc "$image"
  no_secret_in "the settings of $image" docker image inspect "$image"
  copy=$(docker create "$image")
  no_secret_in "the files of $image" docker export "$copy"
  docker rm "$copy" > /dev/null # Otherwise the image cannot be removed later.
done
no_secret_in "a container's settings" docker inspect $(compose ps -aq)
no_secret_in "a log" compose logs setup broker api
# The simulator shows the password on purpose, and nothing else.
grep -v '^InitialAdmin__Password=' demo/secrets.env | cut -d= -f2 > "$work/secrets"
no_secret_in "the output of the command" cat "$work/demo.log"

if [ -n "${GITHUB_ENV:-}" ]; then
  echo "DEMO_SECRETS=$PWD/demo/secrets.env" >> "$GITHUB_ENV"
fi
