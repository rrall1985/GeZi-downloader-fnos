#!/bin/bash
# gezi_auth_roots.sh 容器重建检测测试：fake docker 模拟 inspect/compose。
set -u
cd "$(dirname "$0")/.." || exit 1
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
FAIL=0
check() { # $1=描述 $2=期望子串 $3=实际
  case "$3" in *"$2"*) echo "PASS $1" ;; *) echo "FAIL $1: 期望含 [$2] 实际 [$3]"; FAIL=1 ;; esac
}

cat > "$WORK/docker-compose.yaml" <<'YAML'
services:
  gezi-downloader:
    image: example:1
    environment:
      GEZI_DOWNLOAD_ROOT_HOST: "${TRIM_DATA_SHARE_PATHS}"
      # >>> gezi authorized roots env (auto-generated, do not edit) >>>
      GEZI_AUTHORIZED_ROOTS_JSON: '[]'
      # <<< gezi authorized roots env <<<
    volumes:
      - "${TRIM_DATA_SHARE_PATHS}:/downloads:rw"
      # >>> gezi authorized roots volumes (auto-generated, do not edit) >>>
      # <<< gezi authorized roots volumes <<<
YAML

# fake docker：inspect 按 FAKE_* 环境返回，compose 记录调用
cat > "$WORK/docker" <<'EOS'
#!/bin/bash
echo "$@" >> "$FAKE_DOCKER_LOG"
if [ "$1" = inspect ]; then
  case "$3" in
    *State.Running*) echo "${FAKE_RUNNING:-true}" ;;
    *Config.Env*) printf 'GEZI_AUTHORIZED_ROOTS_JSON=%s\nGEZI_WEB_PASSWORD=secretpw\n' "${FAKE_CURRENT_JSON:-[]}" ;;
    *Mounts*) printf '/data\n/downloads\n%s\n' "${FAKE_MOUNTS:-}" ;;
    *Labels*) echo "gezi-downloader" ;;
  esac
  exit 0
fi
if [ "$1" = compose ]; then
  echo "password=${gezi_web_password:-}" >> "$FAKE_DOCKER_LOG"
  exit "${FAKE_COMPOSE_RC:-0}"
fi
exit 0
EOS
chmod +x "$WORK/docker"

run_sync() {
  FAKE_DOCKER_LOG="$WORK/docker.log" \
  GEZI_DOCKER_BIN="$WORK/docker" \
  GEZI_COMPOSE_FILE="$WORK/docker-compose.yaml" \
  TRIM_DATA_ACCESSIBLE_PATHS="/vol1/1000/data1/downloads" \
  TRIM_DATA_SHARE_PATHS="/vol1/@appshare/gezi-downloader/downloads" \
  TRIM_PKGVAR="$WORK/var" TRIM_APPDEST="$WORK/app" \
  bash fpk/cmd/gezi_auth_roots.sh 2>&1
}

ID=$(printf '%s' "/vol1/1000/data1/downloads" | sha256sum | cut -c1-8)
DESIRED="[{\"id\":\"$ID\",\"host\":\"/vol1/1000/data1/downloads\"}]"

# 1) 容器旧配置（[] 无挂载）→ 应重建且回填密码
: > "$WORK/docker.log"
OUT=$(FAKE_CURRENT_JSON='[]' FAKE_MOUNTS='' run_sync)
check "旧容器触发重建" "compose -f $WORK/docker-compose.yaml -p gezi-downloader up -d --force-recreate" "$(cat "$WORK/docker.log")"
check "重建回填 Web 密码" "password=secretpw" "$(cat "$WORK/docker.log")"
check "日志说明重建完成" "容器重建完成" "$OUT"

# 2) 容器已是期望配置 → 不重建
: > "$WORK/docker.log"
OUT=$(FAKE_CURRENT_JSON="$DESIRED" FAKE_MOUNTS="/mnt/gezi-auth/$ID" run_sync)
check "一致时不重建" "无需重建" "$OUT"
case "$(cat "$WORK/docker.log")" in *compose*) echo "FAIL 一致时不应调用 compose"; FAIL=1 ;; *) echo "PASS 一致时未调用 compose" ;; esac

# 3) 容器未运行 → 不重建
: > "$WORK/docker.log"
OUT=$(FAKE_RUNNING=false FAKE_CURRENT_JSON='[]' run_sync)
check "未运行跳过重建" "容器未运行" "$OUT"

# 4) 关键变量缺失 → 不裸跑 compose
: > "$WORK/docker.log"
OUT=$(FAKE_CURRENT_JSON='[]' TRIM_PKGVAR= run_sync)
# run_sync 内已设置 TRIM_PKGVAR，此处用 env -u 方式重跑
OUT=$(FAKE_DOCKER_LOG="$WORK/docker.log" GEZI_DOCKER_BIN="$WORK/docker" \
  GEZI_COMPOSE_FILE="$WORK/docker-compose.yaml" \
  TRIM_DATA_ACCESSIBLE_PATHS="/vol1/1000/data1/downloads" \
  TRIM_DATA_SHARE_PATHS="/vol1/@appshare/gezi-downloader/downloads" \
  TRIM_APPDEST="$WORK/app" \
  bash fpk/cmd/gezi_auth_roots.sh 2>&1)
check "缺 TRIM_PKGVAR 跳过重建" "缺少 TRIM_PKGVAR" "$OUT"

# 5) compose 重建失败不阻断（exit 0）
FAKE_COMPOSE_RC=1 FAKE_CURRENT_JSON='[]' run_sync >/dev/null 2>&1
[ $? -eq 0 ] && echo "PASS 重建失败仍 exit 0" || { echo "FAIL 重建失败应 exit 0"; FAIL=1; }

exit $FAIL
