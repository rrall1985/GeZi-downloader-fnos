#!/bin/bash
#
# 鸽子下载：把 fnOS「应用设置→访问权限」授权的文件夹同步进 docker-compose。
#
# 背景：用户授权后，生命周期脚本环境变量 TRIM_DATA_ACCESSIBLE_PATHS 给出
# 授权路径（冒号分隔）。静态 compose 无法把冒号列表展开成多个 volume，
# 故由 install/upgrade/config 回调（及 main start）调用本脚本，幂等重写
# compose 中两段标记区段：
#   environment: GEZI_AUTHORIZED_ROOTS_JSON='[{"id":"…","host":"/vol2/…"}]'
#   volumes:     每个授权目录一条 bind 挂载 → 容器 /mnt/gezi-auth/<id>
# id 为宿主路径 sha256 前 8 位（稳定，授权增减不影响已有 id，设置里
# 存的 "@<id>/相对路径" 因此长期有效）。
#
# 约束与兜底：
# - 本脚本任何失败都只记日志并 exit 0，绝不阻断安装/升级/启停。
# - 无授权（变量为空）时生成空区段，等于回到只有默认下载目录。
# - 路径含冒号是 fnOS 冒号分隔格式的固有限制：含冒号的授权路径会被
#   拆错（不以 / 开头的片段会被跳过），请避免授权带冒号的目录名。
# - 只重写标记区段，compose 其它行（含 CI sed 的镜像 tag）原样保留；
#   标记缺失时在 GEZI_DOWNLOAD_ROOT_HOST / /downloads 卷行后补插。
# - 原子替换：同目录临时文件写完校验标记齐全后再 mv 覆盖。

gezi_auth_log() {
  echo "[gezi-auth-roots] $*" >&2
  if [ -n "${TRIM_TEMP_LOGFILE:-}" ]; then
    echo "[gezi-auth-roots] $*" >> "$TRIM_TEMP_LOGFILE" 2>/dev/null || true
  fi
}

# YAML 单引号标量转义：单引号翻倍
gezi_yaml_sq() {
  printf '%s' "$1" | sed "s/'/''/g"
}

# JSON 字符串转义（控制字符已在收集阶段跳过，这里只处理 \ 与 "）
gezi_json_escape() {
  printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'
}

# 宿主路径 -> 稳定 id（sha256 前 8 位；工具缺失时返回空）
gezi_root_id() {
  local sum=""
  if command -v sha256sum >/dev/null 2>&1; then
    sum=$(printf '%s' "$1" | sha256sum 2>/dev/null | cut -c1-8)
  elif command -v shasum >/dev/null 2>&1; then
    sum=$(printf '%s' "$1" | shasum -a 256 2>/dev/null | cut -c1-8)
  elif command -v openssl >/dev/null 2>&1; then
    sum=$(printf '%s' "$1" | openssl dgst -sha256 2>/dev/null \
      | sed 's/.*= *//' | cut -c1-8)
  fi
  case "$sum" in
    *[!0-9a-f]*|'') echo "" ;;
    *) echo "$sum" ;;
  esac
}

# 重写单个 compose 文件的标记区段；$1=文件 $2=env 区段文件 $3=volumes 区段文件
gezi_rewrite_compose() {
  local compose="$1" env_block="$2" vol_block="$3"
  local dir tmp
  dir=$(dirname "$compose")
  tmp=$(mktemp "$dir/.docker-compose.yaml.gezi.XXXXXX" 2>/dev/null) || {
    gezi_auth_log "无法在 $dir 创建临时文件，跳过 $compose"
    return 0
  }
  # 标记已存在时只替换区段内容，不走补插分支（锚点行在标记之前）
  local env_has_marker=0 vol_has_marker=0
  grep -q '# >>> gezi authorized roots env' "$compose" && env_has_marker=1
  grep -q '# >>> gezi authorized roots volumes' "$compose" && vol_has_marker=1
  awk -v envfile="$env_block" -v volfile="$vol_block" \
    -v env_done="$env_has_marker" -v vol_done="$vol_has_marker" \
    -v env_marker="$env_has_marker" -v vol_marker="$vol_has_marker" '
    function emit(file,   line) {
      while ((getline line < file) > 0) print line
      close(file)
    }
    /# >>> gezi authorized roots env/ {
      print; emit(envfile); skip_env = 1; env_done = 1; next
    }
    /# <<< gezi authorized roots env/ { skip_env = 0; print; next }
    skip_env { next }
    /# >>> gezi authorized roots volumes/ {
      print; emit(volfile); skip_vol = 1; vol_done = 1; next
    }
    /# <<< gezi authorized roots volumes/ { skip_vol = 0; print; next }
    skip_vol { next }
    {
      print
      if (!env_done && $0 ~ /GEZI_DOWNLOAD_ROOT_HOST:/) {
        print "      # >>> gezi authorized roots env (auto-generated, do not edit) >>>"
        emit(envfile)
        print "      # <<< gezi authorized roots env <<<"
        env_done = 1
      }
      if (!vol_done && $0 ~ /:\/downloads:/) {
        print "      # >>> gezi authorized roots volumes (auto-generated, do not edit) >>>"
        emit(volfile)
        print "      # <<< gezi authorized roots volumes <<<"
        vol_done = 1
      }
    }
  ' "$compose" > "$tmp" 2>/dev/null
  # 校验：标记与环境变量齐全才替换，否则保留原文件
  if [ ! -s "$tmp" ] \
    || ! grep -q 'gezi authorized roots env' "$tmp" \
    || ! grep -q 'gezi authorized roots volumes' "$tmp" \
    || ! grep -q 'GEZI_AUTHORIZED_ROOTS_JSON' "$tmp"; then
    gezi_auth_log "生成结果校验失败，保留原 compose：$compose"
    rm -f "$tmp"
    return 0
  fi
  chmod --reference="$compose" "$tmp" 2>/dev/null || chmod 644 "$tmp" 2>/dev/null || true
  if mv -f "$tmp" "$compose" 2>/dev/null; then
    gezi_auth_log "已同步授权目录挂载到 $compose"
  else
    gezi_auth_log "覆盖 compose 失败（权限？）：$compose"
    rm -f "$tmp"
  fi
  return 0
}

gezi_sync_authorized_roots() {
  local accessible="${TRIM_DATA_ACCESSIBLE_PATHS:-}"
  local share_paths="${TRIM_DATA_SHARE_PATHS:-}"

  # ── 收集授权目录（去重、跳过非法/与默认共享目录相同者） ──
  local hosts=() ids=()
  local old_ifs="$IFS"
  IFS=':'
  # shellcheck disable=SC2206
  local segments=($accessible)
  # shellcheck disable=SC2206
  local share_segments=($share_paths)
  IFS="$old_ifs"

  local seg host id dup s i
  for seg in "${segments[@]}"; do
    host="$seg"
    # 去尾随斜杠（根目录 "/" 本身不挂载，跳过）
    while [ "${#host}" -gt 1 ] && [ "${host%/}" != "$host" ]; do
      host="${host%/}"
    done
    case "$host" in
      ''|'/') continue ;;
      /*) ;;
      *) gezi_auth_log "跳过非绝对授权路径：$host"; continue ;;
    esac
    case "$host" in
      *[[:cntrl:]]*) gezi_auth_log "跳过含控制字符的授权路径"; continue ;;
    esac
    dup=0
    for s in "${share_segments[@]}"; do
      [ "$host" = "${s%/}" ] && dup=1
    done
    for s in "${hosts[@]}"; do
      [ "$host" = "$s" ] && dup=1
    done
    if [ "$dup" = 1 ]; then
      gezi_auth_log "跳过重复/默认共享目录：$host"
      continue
    fi
    id=$(gezi_root_id "$host")
    if [ -z "$id" ]; then
      gezi_auth_log "无可用 sha256 工具，跳过授权目录：$host"
      continue
    fi
    # id 碰撞（8 位十六进制极低概率）：后续者加长到 16 位区分
    for i in "${!ids[@]}"; do
      if [ "${ids[$i]}" = "$id" ]; then
        id=$(printf '%s' "$host" | sha256sum 2>/dev/null | cut -c1-16)
        [ -n "$id" ] || id="${id}dup$i"
      fi
    done
    hosts+=("$host")
    ids+=("$id")
  done

  # ── 生成两个标记区段内容 ──
  local work env_block vol_block json item
  work=$(mktemp -d 2>/dev/null) || { gezi_auth_log "mktemp 失败"; return 0; }
  env_block="$work/env.block"
  vol_block="$work/vol.block"
  json='['
  : > "$vol_block"
  for i in "${!hosts[@]}"; do
    host="${hosts[$i]}"
    id="${ids[$i]}"
    [ "$i" -gt 0 ] && json="$json,"
    item="{\"id\":\"$id\",\"host\":\"$(gezi_json_escape "$host")\"}"
    json="$json$item"
    {
      echo "      - type: bind"
      echo "        source: '$(gezi_yaml_sq "$host")'"
      echo "        target: /mnt/gezi-auth/$id"
      echo "        read_only: false"
    } >> "$vol_block"
  done
  json="$json]"
  echo "      GEZI_AUTHORIZED_ROOTS_JSON: '$(gezi_yaml_sq "$json")'" > "$env_block"

  # ── 定位 compose 文件（候选去重；GEZI_COMPOSE_FILE 供本地测试覆盖） ──
  local candidates=()
  if [ -n "${GEZI_COMPOSE_FILE:-}" ]; then
    candidates=("$GEZI_COMPOSE_FILE")
  else
    [ -n "${TRIM_APPDEST:-}" ] \
      && candidates+=("$TRIM_APPDEST/docker/docker-compose.yaml")
    candidates+=("/var/apps/${TRIM_APPNAME:-gezi-downloader}/target/docker/docker-compose.yaml")
  fi
  local seen=" " compose real
  for compose in "${candidates[@]}"; do
    [ -f "$compose" ] || continue
    real=$(readlink -f "$compose" 2>/dev/null || echo "$compose")
    case "$seen" in *" $real "*) continue ;; esac
    seen="$seen$real "
    gezi_rewrite_compose "$compose" "$env_block" "$vol_block"
  done
  if [ "$seen" = " " ]; then
    gezi_auth_log "未找到 docker-compose.yaml，跳过授权目录同步"
  fi
  rm -rf "$work"
  gezi_auth_log "授权目录同步完成：${#hosts[@]} 个"
  return 0
}

# 直接执行时跑同步；被 source 时只定义函数。永远 exit 0 不阻断生命周期。
if [ "${BASH_SOURCE[0]:-$0}" = "$0" ]; then
  gezi_sync_authorized_roots || true
  exit 0
fi
