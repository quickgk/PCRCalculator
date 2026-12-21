# 在 Ubuntu 上低成本测试批跑性能

本工具供 axis-batch-1 及其升级版使用。OpenAI Codex 受 quickgk 委托修改，遵循仓库 LICENSE。普通运行仍使用 run.sh。短测不会导出用于正式使用的优化工作簿，不能用它接续生产批次。

## 第五轮可选协程版本

[验证提交 635ebb33](https://github.com/quickgk/PCRCalculator/commit/635ebb33f4a450541fa143bebaaddc26e7e4ea3c) 的 [Ubuntu 验证与打包](https://github.com/quickgk/PCRCalculator/actions/runs/50808283695) 已通过。默认升级仍使用第四轮战斗代码。只有给升级程序指定 `--fast-coroutines` 才会选用另外四份离线编译输入。该开关与 `--adaptive` 分开控制，生成目录的 `axis-build.json` 记录两项选择。旧批次用原程序续跑。

候选版将 Buff 等待放在已有协程数据对象上，按原顺序逐次检查暂停、禁用、严格大于的浮点到期条件和驱散标记。保留初次推进和清理位置。延迟技能改用当前动作偏移量与局部函数。未采用印记缓存。共享源码和普通服务器编译列表保持原样。自动验证包括 11,264 个计时用例、默认与候选编译、合成五种子跨版本回放。真实队伍在 Windows 另行核验，尚无真实 Ubuntu 队伍的吞吐结论。

### Ubuntu 小规模对照

登录 GitHub 下载[第五轮升级包 axis-batch-upgrade.zip](https://github.com/quickgk/PCRCalculator/actions/runs/50808283695/artifacts/17441695138)，另存[配套脚本 verify-v5.py](../scripts/AxisThroughput/verify-v5.py)，都放入主目录。脚本单独提供，绑定本次产物的 SHA-256。产物过期或另一次构建的 ZIP 不能直接套用该脚本。准备前请确认有两份 app、src、db、xlsx 的剩余空间，Ubuntu 需要 Python 3.9+、tar、bash 和 .NET 8 ASP.NET Core 运行时。

```bash
cd ~
python3 verify-v5.py prepare ~/axis-batch-v3
```

把参数换成现有批跑根目录即可。脚本核对 ZIP、生成 `~/axis-v5-check/control` 与 `~/axis-v5-check/candidate` 并检查选表。不启动模拟，不覆盖已有目录。需要对照时另行执行以下命令。

```bash
python3 ~/verify-v5.py compare
```

默认版生成 D32 和 D42 各 32 条候选，候选版按相同输入与种子回放。每版共 320 场，最多 16 线程，每份每版预算 60 秒。结果保存在两个目录各自的 `benchmarks` 下。两份均应显示“固定回放一致”。优先核对 `trace_equal`，再检查 `sim_s_delta_pct`。短测包含首次加载，不能直接外推万代耗时。固定回放期间，旧入口可能在内部日志中报告“未完成指定代数”。仅当 benchmark.sh 通过完成标记、场数及逐场输出核对时，才视为固定回放成功。常规搜索中的同名错误需要排查。

## 第四轮安装

登录 GitHub 下载 [第四轮 axis-batch-upgrade.zip](https://github.com/quickgk/PCRCalculator/actions/runs/50586529095/artifacts/17349787138)，放到主目录，命名为 axis-batch-upgrade-v4.zip。[验证运行](https://github.com/quickgk/PCRCalculator/actions/runs/50586529095) 对应提交 [5c7f8eaa](https://github.com/quickgk/PCRCalculator/commit/5c7f8eaaa7c93d5bd7539eb4f1ac253392a5c10e)，编译、并发与模型回归、跨任务缓存隔离、自适应边界、五种子回放、离线升级与 Linux 打包均通过。该产物受 GitHub 保留策略影响。需要原批跑目录、Python 3.9 以上和 .NET 8。请先确认有足够空间复制 app、src、db 和 xlsx。原目录、历史结果和原始入口会保留。每次使用新目录、新批次名。

```bash
cd ~ &&
echo '423fca90be5db8588af18372902c45ef90b2b57cb5a26a7f32d95428b717b34f  axis-batch-upgrade-v4.zip' | sha256sum -c - &&
mkdir axis-kit-v4 && cd axis-kit-v4 &&
unzip -n ../axis-batch-upgrade-v4.zip &&
tar -xzf axis-batch-kit.tar.gz &&
python3 axis-batch-kit/upgrade.py ../axis-batch-v3 ../axis-batch-v4
```

默认按指定代数执行。希望测试自适应模式时，在上面最后一行的 upgrade.py 后加 `--adaptive`，目标目录另取名 axis-batch-v4-adaptive。只在编译临时目录调整原版入口的完成检查和导出代数。正式运行的请求上限、实际完成代数分别记录。不能识别的入口将中止升级。原版 rebuild.py 不会重现这些改动。

### 先用旧数据，不启动模拟

```bash
cd ~/axis-batch-v4
python3 analyze.py ~/axis-batch-v3/results/run_v3_01
```

工具要求同批次的完整 summary.csv 和 performance.csv，按顺序校验模拟数、代数、评估数及最终均伤和行数。一旦检测到不一致就停止。旧版每百代采样只能看到改善所在的区间。无固定在 6700 代触发的策略。常规语义搜索的随机数、并发完成顺序、第一战斗种子驱动的开关轨迹和停滞 15 代后的种群重建都可能影响出现时间。离线回测按已有采样点估算，不保证新搜索的最终收益。

### 短测与统计

```bash
cd ~/axis-batch-v4
bash benchmark.sh --files D32 --replay ~/axis-batch-v3/benchmarks/replay_v3 --threads 16 --name replay_v4
```

只有固定回放一致才继续评估吞吐。正式运行可在 bash run.sh 前加 `PCRCALC_AXIS_METRICS=1`。短测忽略自适应设置。自适应仅用于五种子无目押轻量化批跑，最少跑到第 7000 代或指定上限，之后连续 1000 代没有更高复核伤害或同伤更少操作行就停止，最多 10000 代。每个判断点等待在途任务结束。达到上限前还可能出现新的突破，重视完整搜索时请保留固定版。

| performance.csv 字段 | 含义 |
| --- | --- |
| window_1、window_2、screen_1、screen_2 | 前一、二种子的窗口失败及伤害筛除次数 |
| high_score、high_rows、high_limit、high_gate | 未走缓存的最高完整语义评分、候选行数、行数限制和首道判定。proof_ok 仍需进入前沿并由入口复核 |
| semantic_*、probe_* | 分别统计语义候选和开关试探。no_input 无解，damage 伤害低，rows 行数超限，tie 同伤同行数，frontier 未改善前沿，replay 证明失败，accepted 进入前沿 |
| rejected_mean、rejected_rows、rejected_limit、rejected_reason、rejected_source | 最高被拒均伤及对应门槛、原因、来源。搜索评分、服务端前沿和最终工作簿是不同阶段 |
| verified_events、verified_at、verified_source | 本次采样间新增的最优复核记录，以竖线分隔，每项为完成评估数/来源/上次种群重建代数。后两列为最近一次改善的代数和来源 |
| restarts、injected、last_restart、best_score_at | 重建次数、注入总数、最近重建代数和搜索分数最高时的代数 |
| adaptive、requested_eval、stop_reason | 是否开启、请求次数和停止原因。plateau 为停滞，cap 为自适应硬上限，limit 为达到请求上限 |
| sampled_sim、sampled_frames、frame_*_ms | 抽样场次、帧数及各阶段累计时间。多线程计时可叠加，不能直接除以任务墙钟时间 |
| seed_capacity、seed_lookups、seed、joined | 已完成种子缓存容量、查询总数、直接命中和并发合并次数 |
| skill_hits、skill_misses | 技能树复用次数和重新展开次数，空输入直接跳过 |

通常无需调整。可用 `PCRCALC_AXIS_FRAME_EVERY=0` 关闭逐帧抽样，默认开启统计时每 64 场采 1 场。用 `PCRCALC_AXIS_SKILL_CACHE=0` 比较技能树复用关闭的情况。该缓存只在同一任务、同一工作线程、固定只读数据库和相同等级下生效，返回独立字典。种子缓存默认 2048 条，`PCRCALC_SEED_JOIN_ONLY=1` 仅合并并发中的相同请求，后续重复请求会重新模拟。每次对照只改一项。

## 历史版本　升级到第三轮

请登录 GitHub 下载 [axis-batch-upgrade.zip](https://github.com/quickgk/PCRCalculator/actions/runs/50468873617/artifacts/17302480835) 并放到服务器主目录。外层 ZIP 的 SHA-256 为 `726d682f232bcabd3bba4ee33095402137d7fc6ac13d2e78ad38b455e8e0f367`。需要 Python 3.9 以上、.NET 8 和原有依赖，不必另装 SDK。请在旧批次结束后操作，确认空间足够复制 app、src、db 和 xlsx。仅使用自己可信的批跑目录和私有入口 src/*.cs。文件名相同的旧版升级包不能代替本轮产物。

```bash
cd ~ &&
mkdir axis-kit-v3 && cd axis-kit-v3 &&
unzip -n ../axis-batch-upgrade.zip &&
tar -xzf axis-batch-kit.tar.gz &&
python3 axis-batch-kit/upgrade.py ../axis-batch-v2 ../axis-batch-v3
```

工具使用原来的私有入口在本机编译。保留原目录和旧批次，目标目录已经存在时会停止。不要用标准服务端包覆盖批跑程序。

## 第三轮批跑优化

本轮修改只在离线批跑版启用优化路径。原有搜索次数、五个战斗种子、提前筛选、独立复核和缓存容量不变。请保留第二轮安装目录及其 benchmarks，便于低成本对照。

| 提交 | 改动及验证边界 |
| --- | --- |
| [初始化](https://github.com/quickgk/PCRCalculator/commit/1b9189c090b6d05a10c6f8b361887fb57edd6b49) | 有属性技能树或大师技能树配置时，复用本次请求刚展开的技能等级。玩家组持有独立副本，不在任务间缓存。对强化等级按键的排序名次取值，首级和满级只查最小、最大键 |
| [战斗循环](https://github.com/quickgk/PCRCalculator/commit/9f8fcce7aeaf7dfd1e2935162b7f0b31262a900c) | 仅在开启逐帧诊断时读取逐帧线程分配量。任务的 setup、battle、response、alloc、gc_ms 计量仍保留。技能目标快照复用当前角色的私有列表，保留原顺序及重复项 |
| [语义轴](https://github.com/quickgk/PCRCalculator/commit/e3632c6c743ee86e0888a318ba17a1b7a47e1f73) | 按每路长度创建队列，保留空路、阻塞位和基因位置。先观察锚点，再跳过与当前等待类型无关的技能就绪判断 |

[Ubuntu 22.04 验证](https://github.com/quickgk/PCRCalculator/actions/runs/50468873617)通过。[本轮测试](https://github.com/quickgk/PCRCalculator/commit/063b33481b6d032e1227fa5adfa7559bd96f6848)以 a8848e6 为语义轴基线，在 768 个合成帧中比较 32256 个值，包括队列顺序、触发计数、延迟、锚点帧和 UB 次数。所有对照项一致，合成角色的技能就绪读取从 16102 次变为 4123 次。另检查了 960 组强化等级选择、敌我两侧目标快照、五种子回放与超时退出。[标准编译](https://github.com/quickgk/PCRCalculator/actions/runs/50468873632)为 0 错误、173 条警告，未发布 Release。

这些用例使用构造的角色和临时入口，未使用实际数据库、工作簿或私有批跑入口。读取次数变化不能折算为实际吞吐变化。本次升级包内的 BENCHMARK.md 在打包时仍为第二轮说明，安装和对照请以本文为准。

### 在同一台机器比较两个版本

先关闭其他计算任务。新版本使用相同数据库、私有入口和工作簿。下例每个版本运行 64 条候选、每条 5 个种子，完成后立即退出。每条命令的秒数为含初始化的预算。基准和回放路径中只要有一个已存在，请更换批次名和对应的回放路径。

```bash
cd ~/axis-batch-v2 &&
bash benchmark.sh --files D32 --threads 16 --fixed 64 --seconds 30 --name fixed_v2 &&
cd ~/axis-batch-v3 &&
bash benchmark.sh --files D32 --threads 16 --replay ../axis-batch-v2/benchmarks/fixed_v2 --seconds 30 --name replay_v3
```

先检查 benchmarks/replay_v3/summary.csv 中的 trace_equal。只有 True 才继续比较。固定回放对照语义战斗，不验证整轮搜索的最优结果。单次短测受启动和 JIT 影响，不能直接折算整批节省时间。已有相同参数的搜索基线时，可选用下面的命令复用旧结果，无需重跑旧版。

```bash
cd ~/axis-batch-v3 &&
bash benchmark.sh --files D32 --threads 16 --seconds 30 --compare ../axis-batch-v2/benchmarks/probe01 --name probe02
```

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
