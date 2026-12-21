#!/bin/bash
# 汇总对比：cmp.sh 目录... 每个场景一行（完成单数 / 退让次数,秒 / 让位次数,秒 / 被挡住秒 / 停 10 分钟次数 / 超上限），末行是合计
cd "$(dirname "$0")" || exit 1
for d in "$@"; do
  echo "== $d"
  grep -HE '^(结束|!!!|退让)' bin/results/"$d"/*.txt | sed -E 's/^.*\/([^/]*)\.txt:/\1 /' | awk '
    /完成/ { match($0, /完成 [0-9]+/); done[$1] = substr($0, RSTART, RLENGTH); gsub(/[^0-9]/, "", done[$1]); order[++n] = $1 }
    /退让/ { t = $0; sub(/^[^ ]+ /, "", t); gsub(/[^0-9]+/, " ", t); split(t, x, " "); v[$1] = sprintf("退让 %d 次 %d 秒，让位 %d 次 %d 秒，被挡 %d 秒，停10分 %d，超上限 %d", x[1], x[2], x[3], x[4], x[5], x[7], x[8]); for (i = 1; i <= 8; i++) s[i] += x[i] }
    END { for (i = 1; i <= n; i++) { printf "%-18s 完成 %d  %s\n", order[i], done[order[i]], v[order[i]]; sum += done[order[i]] }
      printf "%-18s 完成 %d  退让 %d 次 %d 秒，让位 %d 次 %d 秒，被挡 %d 秒，停10分 %d，超上限 %d\n", "合计", sum, s[1], s[2], s[3], s[4], s[5], s[7], s[8] }'
done
