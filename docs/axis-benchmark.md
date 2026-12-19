# 在 Ubuntu 上低成本测试批跑性能

本工具供 axis-batch-1 及其升级版使用。OpenAI Codex 受 quickgk 委托修改，遵循仓库 LICENSE。普通运行仍使用 run.sh。短测不会导出用于正式使用的优化工作簿，不能用它接续生产批次。

## 升级

下载本轮 Actions 的 [axis-batch-upgrade.zip](https://github.com/quickgk/PCRCalculator/actions/runs/50465510185/artifacts/17300433760)，并放在原批跑目录的上一级。以下示例假设已有目录叫 axis-batch-fast。请在旧批次结束后操作，确认有空间复制一份 app、src、db 和 xlsx。原目录中的 src/*.cs 必须来自自己的可信批跑包。需要 Python 3.9 以上、.NET 8 和原有依赖，不必另装 SDK。

```bash
mkdir axis-kit-round2 && cd axis-kit-round2
unzip -n ../axis-batch-upgrade.zip
tar -xzf axis-batch-kit.tar.gz
python3 axis-batch-kit/upgrade.py ../axis-batch-fast ../axis-batch-v2
cd ../axis-batch-v2
```

工具使用原来的私有入口在本机编译。保留原目录和旧批次，目标目录已经存在时会停止。不要用标准服务端包覆盖批跑程序。

## 最省算力的方式

直接在下一次正式计算时启用统计，不另跑整批测试。沿用同一组线程和缓存配置，批次名使用新的名称。

```bash
export PCRCALC_AXIS_METRICS=1
export PCRCALC_AXIS_INTERVAL=100
nohup bash run.sh 10000 16 production02 >production02.log 2>&1 &
```

打开 results/production02/performance.csv 即可查看进度。每份表使用独立 job，按实际启动顺序追加。每 100 代写一次 interval，收尾写 final 或 stopped。遇到整百代终点，末行与最后一个 interval 的代数会相同。所有计数为本任务累计值，汇总用 final，区间值在同一 job 内相减。开启统计不需要额外轮询，不消耗待导出候选。原 AXIS_PERF 行保留。

## 选表检查

```bash
bash benchmark.sh --files D32,D31,D52 --dry-run
```

短测从安装目录的 xlsx 文件夹里查找原始工作簿。编号 D32 可以匹配 D32.xlsx、D32-D3-测试队伍-12345w.xlsx 等以编号加连字符、下划线或空格开头的文件，不会选中 D320。匹配时忽略大小写和 Excel 临时文件。多个同号文件时会停止并列出候选，请用 --files 指定带扩展名的完整文件名。--dry-run 只核对文件与可选基线，不启动战斗，也不创建结果目录。

结果路径和 summary.csv 的 file 列沿用短编号，source 列记录原始文件名。已有第二轮版本只要更新同一目录的 benchmark.py，不需要再次升级引擎或给输入表改名。

## 单表试跑与限时搜索

先用 D32 试跑。若升级版目录没有该表，替换成自己的文件名。单表进程预算包括加载时间，临近结束时提前约一秒停止领取新任务，留时间完成在途模拟。超时时只终止脚本创建的进程组，回收和目录整理可能另需少量时间。加载超时或没有有效样本时返回失败，停止剩余表，不自动重试。

```bash
bash benchmark.sh --files D32 --seconds 30 --name probe01
bash benchmark.sh --files D32,D31,D52 --seconds 60 --threads 16 --name base16
bash benchmark.sh --files D32,D31,D52 --seconds 60 --threads 14 --compare benchmarks/base16 --name test14
```

只运行第一条就能看单表开销。后两条按需执行，不要并行跑。默认按 D32、D31、D52 顺序各测 60 秒，默认线程数为可用逻辑处理器数与 16 的较小值。--generations 可设搜索代数上限，默认 10000 代，时间和代数先到先停。--seed 默认为 666，仅指定搜索随机种子，多线程完成顺序和探测时机仍可能改变结果。五个战斗种子由已有工作簿及入口决定。

每份输入放入隔离目录，使用独立的启动文件、程序集和结果路径。大型资源和 db 仍与安装目录共享，原引擎可能缓存缺少的资源。不要同时运行正式计算。新目录 benchmarks/批次名/ 下的 summary.csv 给出每表吞吐、命中率、分配量、GC 和对照变化，文件子目录中保存 performance.csv 和运行日志。--compare 要求输入校验值、搜索种子、预算及代数上限相同。比较线程或缓存时一次只改变一个条件，参照 environment.json 和 axis-build.json。已有名称、输入缺失或对照不匹配时拒绝开始。

## 固定候选回放

```bash
bash benchmark.sh --files D32 --fixed 64 --seconds 30 --name samples
bash benchmark.sh --files D32 --replay benchmarks/samples --seconds 30 --name repeat
```

第一次生成并保存 64 条语义候选轴，逐条跑工作簿的五个种子。第二次读取完全相同的候选和种子，核对每场伤害、帧数、结果、适应度、UB 计数、技能计数、窗口和轨迹。两个版本可以使用同一份基准目录，--replay 接受绝对路径。逐场输出见 replay.jsonl。出现差异时 summary.csv 的 trace_equal 为 False，命令退出码为 1。候选文件和结果在本机保存，可能含阵容信息，请勿随意公开。

固定回放绕过整轴缓存、单种子缓存、GA 和提前筛选，用于比较相同战斗工作量。固定回放没有 GA 代数和复核最优轴，不参与正式导出。总耗时包含调度和记录，不能用作正式迭代耗时。时限过短时不报告部分样本的加速比。

## 如何读日志

| 字段 | 含义 |
| --- | --- |
| sim_s、eval_s | 任务内每秒实际模拟场数、每秒候选评估数。后者包含整轴缓存命中 |
| best_score | 当前最高有效评估分，未必是最终导出轴 |
| verified_mean、verified_rows | 当前任务在五种子独立复核后观察到的最佳入选候选均伤与行数，空值表示暂无 |
| baseline_mean、baseline_rows | 当前保留基准的均伤及操作行数，最终选择仍以导出文件为准 |
| checks、fast_reject | 遍历的前缀条目及通过第二位预筛直接排除的条目。两者之差是完整前缀比较次数 |
| alloc、rss、managed | 进程累计托管分配增量、当前进程常驻内存、当前托管堆估计，单位为字节 |
| gc_ms、gc_pct | GC 暂停毫秒数及其占任务时间的比例 |
| setup、battle、response 的 _ms 和 _alloc | 模拟线程在初始化、战斗循环和整理结果时累计的耗时与分配字节数。多线程时间可重叠，不能当作整机 CPU 时间或直接与墙钟时间相加 |
| mib_per_sim | 进程累计分配增量除以场次，包含搜索开销 |
| *_delta_pct | 相对基线的百分比变化，基线为零时留空。吞吐越高越好，分配越低越好 |

暂停或终止程序可能来不及写最后一行。计时包含首次加载后的 JIT 影响，短测数据只适合筛选方向。请同时核对最终蓝字伤害、操作行数和按键数。

## 第二轮验证记录

- [第一阶段](https://github.com/quickgk/PCRCalculator/commit/38c029043d5ea1e961a0db9d82193b3be3af5522)用字典记录当前种群的指纹位置，替换及灾变后同步更新索引。缓存继续按原有顺序扫描至多 64 项，用每路第二个有效值的低 12 位快速排除不可能匹配的项。无第二位时不设约束，过滤通过仍要逐项校验。
- [第二阶段](https://github.com/quickgk/PCRCalculator/commit/0ea8c62b6ab985e30fefe99dd4984e7858b11dae)增加分段统计和固定候选回放。批跑专用代码仅在离线工具构建 AXIS_BATCH 版本时启用。HTTP 服务端不采集这些数据。
- [第三阶段](https://github.com/quickgk/PCRCalculator/commit/b3c7e6c323da1ac7e372a2c3f45a9c53c7b07d0b)增加选表、硬时限、报告和配套自动化测试。[Ubuntu 22.04 验证](https://github.com/quickgk/PCRCalculator/actions/runs/50465510185)与 [Release 编译](https://github.com/quickgk/PCRCalculator/actions/runs/50465510071)均通过。编译 0 错误、173 条警告，没有发布 Release。

| 测试 | 本轮结果 |
| --- | --- |
| 前缀匹配 | 人工构造同首值密集桶，16709 次访问中预筛排除了 16706 次。低位碰撞、缺位补零、通配位、64 项边界和种群重建均通过。这是功能用例，不能外推到真实命中率 |
| 原预测回归 | 256 组结果与原模型逐项一致，缓存并发、失败和取消重试通过 |
| 批跑隔离 | 临时入口从三份指定文件逐一读取，未选文件留在原目录。重复目录、无效路径和被修改的候选清单均被拒绝 |
| 统计与时限 | 验证每代采样时 50、100 次评估及收尾记录。5 秒预算下分别检查正常收尾和模拟卡住后的进程回收 |
| 固定回放 | 对 16 份候选分别运行 5 个合成种子，重放 80 场记录一致 |
| 产物 | 升级包外层 ZIP 的 SHA-256 为 `8015fbed1c670e42efd24739cc2e0e552c7472cf1e08ca75e0318cca847d2c31`。下载受 GitHub 的登录、清理和保留策略影响 |

CI 采用替代入口、合成响应和占位表来验证程序行为。没有调用用户的 Ubuntu 服务器，也没有读取真实数据库和输入来测量加速比。需要真实观测时先使用正式运行的 CSV，或仅对单表短测。验证命令和产物构建入口见同一提交的 .github/workflows/axis-throughput.yml。
