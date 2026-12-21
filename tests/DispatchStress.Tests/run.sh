#!/bin/bash
# 并行跑一批压测：run.sh 输出目录 并行数 < 清单。清单每行：名字 场景 小时 每层任务数 种子 [Kernel:配置项=值 ...]
# 先把 Release 程序复制一份再跑，跑的时候可以继续改代码、重新编译。
cd "$(dirname "$0")" || exit 1
out=$1; jobs=${2:-8}
mkdir -p "$out" bin
bin="bin/run-$(basename "$out")"
rm -rf "$bin"; cp -r bin/Release/net8.0 "$bin"
export out bin
grep -v '^\s*$' | xargs -P "$jobs" -L 1 bash -c 'n=$0; timeout 3000 "./$bin/DispatchStress.Tests.exe" "$@" > "$out/$n.txt" 2>&1; echo "退出码 $?" >> "$out/$n.txt"'
for f in "$out"/*.txt; do
  echo "=== $(basename "$f" .txt)：$(tail -1 "$f")，停 10 分钟 $(grep -c '停了 10 分钟' "$f") 次"
  grep -E '^(结束|退让|!!!|每层车数|派车轮|危险动作|最后一轮)|Unhandled|^   at ' "$f" | cut -c1-420 | head -8
done
