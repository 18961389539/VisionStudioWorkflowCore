#!/usr/bin/env bash
# Linux 文件权限与路径回归（linux-platform-gate.sh 的组成步骤，可单独运行）。
#
# 覆盖 Windows→Linux 移植最容易翻车的四个面：
#   1. 入口脚本的可执行位（git 100755）——checkout 后直接 ./scripts/x.sh 才能跑；
#   2. 仓库内大小写冲突路径——Windows 大小写不敏感检出会互相覆盖，Linux 检出会多出文件；
#   3. POSIX 权限模型真实生效（只读目录拒绝写入）——排除宽松挂载/FUSE 伪装成 Linux 门禁；
#   4. 发布路径规范化在空格/非 ASCII/点段/符号链接下的行为（与 publish-runtime.sh 同一契约）。
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

if [[ "$(uname -s)" != Linux* ]]; then
  echo "test-linux-fs: 仅在 Linux 上运行（当前 $(uname -s)），跳过。"
  exit 0
fi

passed=0
failures=0
check() {
  local condition="$1" message="$2"
  if eval "$condition"; then
    printf 'PASS: %s\n' "$message"
    passed=$((passed + 1))
  else
    printf 'FAIL: %s\n' "$message" >&2
    failures=$((failures + 1))
  fi
}

# ---- 1) 入口脚本可执行位：带 shebang 的脚本必须带可执行位（git mode 100755）。
missing_exec=()
while IFS= read -r script; do
  if [[ -x "$script" ]]; then
    continue
  fi
  missing_exec+=("${script#"$ROOT"/}")
done < <(find "$ROOT/scripts" -name '*.sh' -type f | sort)
check '[[ ${#missing_exec[@]} -eq 0 ]]' "所有 scripts/**/*.sh 带可执行位（缺: ${missing_exec[*]:-无}）"

# ---- 2) 大小写冲突：git 索引里不允许存在只差大小写的两条路径。
case_collisions="$(cd "$ROOT" && git ls-files | sort -f | uniq -Di || true)"
check '[[ -z "$case_collisions" ]]' "仓库无大小写冲突路径（冲突: ${case_collisions:-无}）"

# ---- 3) POSIX 权限模型：只读目录必须拒绝写入。
sandbox="$(mktemp -d)"
trap 'chmod -R u+w "$sandbox" 2>/dev/null || true; rm -rf "$sandbox"' EXIT
chmod 555 "$sandbox"
if (set +e; : > "$sandbox/should-fail" 2>/dev/null); then
  check false '只读目录（chmod 555）拒绝创建文件'
else
  check true '只读目录（chmod 555）拒绝创建文件'
fi
chmod 755 "$sandbox"

# ---- 4) 发布路径规范化：空格 + 非 ASCII + 点段 正常化；符号链接与越界必须拒绝。
# shellcheck source=../lib/publish-runtime.sh
source "$ROOT/scripts/lib/publish-runtime.sh"
fake_root="$sandbox/发布 root"
mkdir -p "$fake_root/artifacts"

exotic_out="$fake_root/artifacts/out dir/./nested/../包"
expected_out="$fake_root/artifacts/out dir/包"
exotic_data="$fake_root/data 根"
normalized="$(vs_normalize_publish_paths "$fake_root" "$exotic_out" "$exotic_data" || true)"
normalized_out="${normalized%%$'\n'*}"
normalized_data="${normalized#*$'\n'}"
check '[[ "$normalized_out" == "$expected_out" ]]' \
  "空格/非 ASCII/点段输出路径正常化为 '$expected_out'（得到: '$normalized_out'）"
check '[[ "$normalized_data" == "$exotic_data" ]]' \
  "空格/非 ASCII 数据根路径保留分段（得到: '$normalized_data'）"

ln -s /etc "$fake_root/artifacts/link-out"
if vs_normalize_publish_paths "$fake_root" "$fake_root/artifacts/link-out" "$exotic_data" >/dev/null 2>&1; then
  check false '符号链接输出根被拒绝'
else
  check true '符号链接输出根被拒绝'
fi

if vs_normalize_publish_paths "$fake_root" "$sandbox/outside-artifacts" "$exotic_data" >/dev/null 2>&1; then
  check false 'artifacts 之外的输出路径被拒绝'
else
  check true 'artifacts 之外的输出路径被拒绝'
fi

echo "== test-linux-fs: $passed passed, $failures failed =="
[[ $failures -eq 0 ]]
