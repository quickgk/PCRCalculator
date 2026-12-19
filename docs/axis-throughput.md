# 服务端批量优化性能记录

第二轮批跑升级工具、每 100 代统计和低成本短测见[新版使用说明](axis-benchmark.md)。下方保留第一轮基线和旧版验证结果。

## 阶段一　基线与测量方法

基线为 quickgk/PCRCalculator 的 master 提交 `b827be5c`。范围限定在 .NET 8 服务端的自动优化任务。保留无目押、开关轴轻量化、蓝字伤害及五个固定种子复核。AB 加载、Unity 客户端和工作簿格式不变。

### 为什么先测量

16 个逻辑处理器、16 个模拟线程下，连续九次一秒采样的用户态 CPU 平均约 98.6%，空闲内存约 23.3 GiB，未见换页或 I/O 等待。整机采样无法区分战斗模拟、模型预测、GC 和锁竞争各自的耗时。不要据此预分配数 GB 的缓存。

| 位置 | 基线行为 | 研究方向与边界 |
| --- | --- | --- |
| AddToCacheLocked | 精确表达到 8192 条便清空两张表。前缀按五路首值分桶并在锁内顺序扫描 | 分开限制容量，渐进淘汰，限制单桶扫描次数。仍逐值比对有效前缀，含每路阻塞位，耗尽补零 |
| EvaluateSuffixAsync | 单种子、双种子伤害筛选未通过时不保留已跑的样本 | 只复用本任务同一完整轴及固定种子的语义战斗结果。每次重新判断当前阈值及窗口。随机模式不复用 |
| SimulateLimitedAsync | 不同工作线程可以在同一结果写入前重复派发 | 同键共享执行，异常和取消传递到每个等待者，后续可重试。保留模拟并发上限 |
| ServerSurrogateModel | 每个候选的特征与不确定度都会分配临时数组，模型就绪后每轮尝试 12 个候选 | 复用短寿命的数值空间，禁止复用已发布的结果、模型矩阵和战斗请求 |
| ProposeNextSuffix | 选择父母、预测、排序都占用 stateLock。筛选还会重复排序分数 | 在锁内取一致的模型快照，独立候选在锁外预测。保持随机数、种群、模型更新、轨迹及基线同步 |

### 对照实验

1. 两个版本分别构建 Release，使用相同数据库、工作簿、种子顺序、搜索配置与代数。单次只跑一个服务端，输出放入不同目录，避免续跑逻辑跳过样本。先预热，再分别重复至少三次。先固定 16 线程做版本对照，再测 12、14 线程。
2. 从批处理程序**已有的轮询响应**记录时间及计数。不要新增对同一任务的状态轮询，GetStatus 会取走待处理的开关轴候选。每个任务单独计算相邻样本差值。
3. 每秒实际模拟数用 TotalSimulations 增量除以秒数，计入纯开关回放。每秒非整轴命中评估数用 (EvaluatedCount 增量 − CacheHits 增量) 除以秒数，它可能包含部分样本复用，不能当作唯一轴数。命中率分母为零时不报百分比。
4. 同时比较固定代数的总耗时、相同时长内的最佳复核蓝字伤害、操作行数和按键数。缓存命中也计入代数。异步搜索可能改变候选顺序，应独立复播相同入选轴，核对五个种子各自的结果、伤害、UB 轨迹、窗口及开关状态。
5. 记录峰值 RSS、进程分配量和 GC 暂停。容量调优需同时检查命中、淘汰和前缀查找成本。任务结束要释放缓存，同时保留已导出的候选、状态和最终种群。

### 采样字段

原有状态契约保留，另外返回 ExactCacheHits、PrefixCacheHits、PrefixComparisons（逐条前缀比较次数）、ExactCacheEvictions（淘汰条数）、ElapsedMilliseconds、ProcessAllocatedBytesDelta 和 ProcessGcPauseMillisecondsDelta。后两项是运行期间整个进程的分配量估计及 GC 暂停时间，包含其他工作，不能直接归因于某个工作线程。计时在任务收尾时冻结。

## 阶段二　有界缓存与并发合并

- 精确表默认保存最近 32768 个不同键，FIFO 淘汰。独立前缀索引最多保留 8192 个记录，按五路首值分桶，每次从新到旧最多核对 64 项。超过预算会回到真实评估。前缀仍含阻塞位。
- 语义模拟按完整五路序列及显式种子建键。每个任务单独持有模板和字典。模拟结果发布后只读，命中后继续执行当前筛选、求解和独立回放。空种子列表不启用单种子复用，非固定随机也禁用整轴缓存。
- 同键请求共享一份在途任务。只有负责模拟的线程才克隆请求并进入并发信号量。失败或取消移除在途项，所有等待者收到同一结果或异常。任务结束释放表项，状态继续保留计数。
- SeedCacheHits 表示复用已完成样本，SeedCacheJoins 表示复用在途样本，SeedCacheEvictions 表示被淘汰的样本。它们与 CacheHits 的计量单位不同，不能直接相加。

| 环境变量 | 默认条数 | 允许上限 | 设为 0 |
| --- | ---: | ---: | --- |
| PCRCALC_EXACT_CACHE_ENTRIES | 32768 | 262144 | 禁用整轴及前缀复用 |
| PCRCALC_SEED_CACHE_ENTRIES | 2048 | 32768 | 禁用单种子复用及合并 |

限额在任务创建时读取，不预分配。负数或无法解析的值沿用默认设置。条数不等于字节数，包含轨迹的样本大小受战斗影响。比较原版时使用基线提交。两项均为零仅用于核对无缓存路径。

## 阶段三　模型预测和种群同步

- 每轮在 stateLock 内生成独立的子代并复制各路有效长度，保留当前拟合系数和分解矩阵的只读引用。模型重新拟合会发布新数组。锁外计算候选特征和预测，最后在锁内使用共享随机数打破平局。其他工作线程可以同时更新种群，预测结果仍须经过真实模拟及复核才能入选。
- 特征、非零索引、各路机制及不确定度计算改用固定上限的栈内临时空间。特征与阶段机制显式清零，其他缓冲区在读取前逐项写入。单路线长度上限保持 30。没有共享或回收已发布的战斗结果。
- 只有种群内容发生改变时才重建可行父本和分数视图。新增、替换、灾变均使视图失效。升序表按反向下标读取原降序分位点，仍在每一次筛选时对照当前种群。父本顺序不变。
- 拟合和模型观测仍受 stateLock 保护。保留同步更新顺序，避免在一次预测内混用不同版本的矩阵。需要从真实运行剖析中判断是否值得继续缩短这部分临界区。

## 阶段四　回归和批量版升级

OpenAI Codex 受 quickgk 委托制作的非商业修改版。源码见本仓库的 optimize/axis-throughput 分支，升级包的 build.json 记录了精确的提交链接和 SDK 版本。保留原作者及各依赖的许可声明。

### 在 Ubuntu 22.04 使用现有的 axis-batch-1

从验证任务下载 axis-batch-upgrade，放到原 axis-batch 的上一级目录。外层是 GitHub Actions 的 ZIP 文件。标准 Linux 服务端是另一份产物，不包含自定义 Excel 入口。升级工具只在本机读取你已有的 src/*.cs 和依赖，使用随包的 .NET 8 C# 编译器，无需联网还原 NuGet 包、安装 SDK 或上传数据。

运行前请确认使用的是自己的可信批跑源码，装有 python3、unzip、tar 和原批跑所需的 .NET 8 运行时。等当前批次结束，确认磁盘可再容纳一份 app、db、src 和 xlsx。请在空的解压目录使用以下命令，示例假设原目录为同级 axis-batch。

```bash
unzip -n axis-batch-upgrade.zip
tar -xzf axis-batch-kit.tar.gz
python3 axis-batch-kit/upgrade.py axis-batch axis-batch-fast
cd axis-batch-fast
PCRCALC_AXIS_METRICS=1 bash run.sh 1 16 smoke >smoke.log 2>&1
```

工具只创建新目录，原程序和历史结果保留在原处。新版沿用 run.sh 参数、数据库和输入。原 src/rebuild.py 固定了旧提交，如需再次生成这个版本，请使用本升级工具。若报错或验证不通过，可以直接回到旧目录。不要把两个版本的 results 混用。

核对 smoke 批次的 summary.csv、errors.log、details 和五种子复核，再进行长跑。设置 PCRCALC_AXIS_METRICS=1 会在任务收尾时向标准错误流输出一行 AXIS_PERF，重定向时在批跑日志或 server.log 中查找。eval 是评估次数，sim 是实际模拟次数，exact 和 prefix 记录整轴命中，seed 和 joined 记录样本命中及合并，alloc 和 gc_ms 是进程级分配估计与 GC 暂停毫秒数。

### 开发验证

在具有基线提交的仓库根目录执行 `python3 scripts/AxisThroughput/compare.py`。脚本提取原模型做逐项对照并测量预测函数，使用构造的战斗响应检查任务行为。再运行 `python3 scripts/AxisThroughput/pack_batch.py` 和 `python3 scripts/AxisThroughput/test_batch.py` 构建并测试升级包。打包步骤面向 Linux 构建机，需要 .NET 8 SDK 和全新的 Builds/axis-batch-kit 输出目录。测试入口只验证构建、代数、缓存计数和导出契约，不包含私有表格、数据库或真实战斗数据。

### 已保存的验证结果

测试版本 [0f738fb](https://github.com/quickgk/PCRCalculator/commit/0f738fb71c80a183953d9e4c26de5e4a6b14fb9c)，[Ubuntu 22.04 验证日志](https://github.com/quickgk/PCRCalculator/actions/runs/50455506898) 和 [独立编译记录](https://github.com/quickgk/PCRCalculator/actions/runs/50455506906)。Release 编译 0 错误，173 条警告。未发布 Release。

| 检查 | 结果 |
| --- | --- |
| 模型一致性 | 128 步训练，256 组预测的可行概率、伤害预测、两种不确定度和伤害模型状态均与 b827be5c 一致。跨重新拟合保留的快照通过并发读取验证 |
| 预测微基准 | 预热后 2000 次预测，基线分配 13856000 字节，用时 154.11 ms。复用已捕获快照分配 0 字节，用时 145.27 ms。仅覆盖单线程预测调用，未计入创建快照、生成子代或战斗 |
| 复用与并发 | FIFO 边界、32 个重叠请求、异常与取消后重试、种子及任务隔离、非固定随机绕过均通过 |
| 五种子流程 | 构造响应验证了五次语义模拟与五次独立纯开关回放、阻塞位、尾部前缀命中，以及一场和两场提前筛选不授予可行资格 |
| 批跑工具 | 替代入口编译及运行通过。两代共 100 次评估，含缓存命中。最终种群可导出，原 DLL 未改变，已存在的目标路径被拒绝 |
| 打包 | 两项打包脚本测试和标准 Linux ZIP 完整性检查通过 |

这些测试使用合成战斗响应。尚未在实际 EPYC 机器和 13 份输入上测量吞吐，也未使用实际的私有批跑入口进行端到端回归。不能从预测微基准推算整批加速比例。原版和升级版分别用新批次名运行，以各自结果为准。

- [批跑升级工具](https://github.com/quickgk/PCRCalculator/actions/runs/50455506898/artifacts/17296681187) 的外层 ZIP SHA-256 为 `0e00a002bd991e8ffaef0da50f4b07ad42582f2be16600ea309eec95e5f44173`。
- [标准服务端](https://github.com/quickgk/PCRCalculator/actions/runs/50455506898/artifacts/17295858741) 的外层 ZIP SHA-256 为 `15005e7277e18299980067551c32423ab4dcfb926a9c5ef53cc5215107e8f223`。
- Actions 产物受仓库保留和清理策略限制。过期后可以用同一提交及上述步骤重新生成。

| 阶段 | 独立提交 |
| --- | --- |
| 一 | [基线及测量](https://github.com/quickgk/PCRCalculator/commit/c31a16c6e42052126c1d6fd50206d5b725596b55) |
| 二 | [有界缓存及合并](https://github.com/quickgk/PCRCalculator/commit/0dcad28ac321d7535d886d705348c519b4a20ccf) |
| 三 | [预测和种群锁](https://github.com/quickgk/PCRCalculator/commit/363010c0aa1249fd6bba43ae2c76c61a9777c581) |
| 四 | [回归工程](https://github.com/quickgk/PCRCalculator/commit/243e54834382087a0a13532957eb6086e555306a)、[离线批跑升级](https://github.com/quickgk/PCRCalculator/commit/0f738fb71c80a183953d9e4c26de5e4a6b14fb9c) |
