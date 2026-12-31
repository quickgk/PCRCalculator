using Elements;
using Elements.Battle;
using Newtonsoft.Json.Linq;
using PCRCaculator.Guild;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using System.Net.Http;

namespace PCRCaculator
{
    public class RemoteSimulator : IDisposable
    {
        private const int ExpectedDamageSampleCount = 5;
        private readonly OfflineServerSession server;
        private JObject request;
        private IReadOnlyList<int> expectedDamageSeeds;
        private object expectedDamageSeedLock;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly CancellationToken taskToken;
        private int disposed;

        public RemoteSimulator()
        {
            taskToken = lifetime.Token;
            server = OfflineServerManager.Acquire();
        }

        internal RemoteSimulator(RemoteSimulator source)
        {
            taskToken = lifetime.Token;
            server = source.server;
            request = source.request;
        }

        internal static string GetServerContext()
        {
#if UNITY_5_3_OR_NEWER
            return (MainManager.Instance == null ? "" : JsonConvert.SerializeObject(MainManager.Instance.Version))
                + "\n" + UnityEngine.Application.persistentDataPath;
#else
            return (Environment.GetEnvironmentVariable("PCRCALC_VERSION_DATA") ?? "") + "\n"
                + (Environment.GetEnvironmentVariable("PCRCALC_PERSISTENT_DATA_PATH") ?? "");
#endif
        }

        public static string GetHostRuntimeId()
        {
            var architecture = RuntimeInformation.OSArchitecture;
            if (architecture != Architecture.Arm64 && architecture != Architecture.X64)
                throw new PlatformNotSupportedException("脱机模拟仅支持 x64 或 ARM64 桌面系统。");
            var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
                : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
                : throw new PlatformNotSupportedException("此系统不支持脱机模拟。");
            return os + (architecture == Architecture.Arm64 ? "-arm64" : "-x64");
        }

        public static string GetDotnetPath()
        {
            var configured = Environment.GetEnvironmentVariable("PCRCALC_DOTNET_PATH");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (!File.Exists(configured))
                    throw new FileNotFoundException("PCRCALC_DOTNET_PATH 指定的 dotnet 不存在。", configured);
                return Path.GetFullPath(configured);
            }
            var executable = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet";
            var directories = new List<string>();
            var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrWhiteSpace(dotnetRoot))
                directories.Add(dotnetRoot);
            directories.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
            directories.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
            directories.Add("/usr/local/share/dotnet");
            directories.Add("/usr/local/share/dotnet/x64");
            directories.Add("/opt/homebrew/bin");
            directories.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"));
            foreach (var directory in directories.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var candidate = Path.Combine(directory, executable);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            return executable;
        }

        public static string GetEditorServerDirectory()
        {
            return Path.Combine(GetProjectRoot(), "server", GetHostRuntimeId());
        }

        private static string GetProjectRoot()
        {
#if UNITY_5_3_OR_NEWER
            return Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
#else
            return AppContext.BaseDirectory;
#endif
        }

        internal static ProcessStartInfo CreateServerStartInfo(int port)
        {
            var directories = new List<string>();
#if UNITY_EDITOR
            directories.Add(GetEditorServerDirectory());
            directories.Add(Path.Combine(GetProjectRoot(), "server"));
#elif UNITY_STANDALONE_OSX
            directories.Add(Path.Combine(UnityEngine.Application.dataPath, "Resources", "server"));
            // Also accept the older server directory beside the .app.
            directories.Add(Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..", "..", "server")));
#elif UNITY_5_3_OR_NEWER
            directories.Add(Path.Combine(GetProjectRoot(), "server"));
#else
            directories.Add(Path.Combine(AppContext.BaseDirectory, "server"));
#endif
            var executable = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? "PCRCalculatorServer.exe" : "PCRCalculatorServer";
            var arguments = $"--server --port {port} --host localhost";
            foreach (var directory in directories)
            {
                var path = Path.Combine(directory, executable);
                if (File.Exists(path))
                    return ServerStartInfo(path, arguments, directory);
            }
#if UNITY_EDITOR
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                var directory = Path.Combine(GetProjectRoot(), "PCRCalculatorServer", "bin", configuration, "net8.0");
                var assembly = Path.Combine(directory, "PCRCalculatorServer.dll");
                if (File.Exists(assembly))
                    return ServerStartInfo(GetDotnetPath(), "\"" + assembly + "\" " + arguments, directory);
            }
            throw new FileNotFoundException("找不到脱机模拟程序。请先 dotnet build PCRCalculatorServer/PCRCalculatorServer.csproj，或使用 PCR Build/Prepare Offline Server (Editor)。");
#else
            throw new FileNotFoundException("找不到随客户端打包的脱机模拟程序：" + Path.Combine(directories[0], executable));
#endif
        }

        private static ProcessStartInfo ServerStartInfo(string path, string arguments, string directory)
        {
            var info = new ProcessStartInfo(path, arguments)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR")))
                info.EnvironmentVariables["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(directory, ".net_extract");
#if UNITY_5_3_OR_NEWER
            // The companion's own save file may select a different database version.
            if (MainManager.Instance != null && MainManager.Instance.Version != null)
                info.EnvironmentVariables["PCRCALC_VERSION_DATA"] = JsonConvert.SerializeObject(MainManager.Instance.Version.ForOfflineServer());
            info.EnvironmentVariables["PCRCALC_PERSISTENT_DATA_PATH"] = UnityEngine.Application.persistentDataPath;
#endif
            return info;
        }

        public void CreateRequest()
        {
            CreateRequest(GuildManager.Instance.GetBattleData(true));
            // Batch calculation intentionally uses a fresh seed for each simulation.
            request["Settings"]["UseFixedRandomSeed"] = false;
        }

        public void CreateRequest(GuildBattleData battleData)
        {
            var request = new BattleSimulationRequest();
            var settings = battleData.SettingData;
            var group = settings.GetCurrentPlayerGroup();
            if (group.importedAxis != null)
            {
                const string message = "图文轴不能批量计算";
                MainManager.Instance?.WindowMessage(message);
                throw new InvalidOperationException(message);
            }

            request.BattleTime = settings.limitTime;
            request.GuildEnemyList = battleData.enemyData.Select(e => e.enemy_id).ToList();
            request.BossHpByEnemyId = group.bossHpByEnemyId;
            request.WaveGroupId = group.waveGroupId;
            request.InvasionPartyIndex = group.invasionPartyIndex;
            request.InvasionRelicIds = group.invasionRelicIds;
            request.SreBurstDown = group.sreBurstDown;
            request.SreBurstEnd = group.sreBurstEnd;
            request.SreSupportUnitId = group.sreSupportUnitId;
            request.TrialClanBattleInfinityHpModeKey = group.trialClanBattleInfinityHpModeKey;
            request.TrialBattleInfinityHpActiveQuestIds = group.trialBattleInfinityHpActiveQuestIds;
            request.SekaiCurrentBossHp = group.sekaiCurrentBossHp;
            request.LabyrinthQuestId = group.labyrinthQuestId;
            request.LabyrinthDifficulty = group.labyrinthDifficulty;

            request.IsAutoMode = battleData.isAutoMode;
            request.IsGuildBattle = true;
            request.IsSemanMode = battleData.isSemanMode;
            request.IsSetMode = battleData.isSetMode;
            request.IsSkipping = true;
            request.IsTalentQuest = GuildManager.Instance.IsTalentQuestBoss;
            request.UseSequenceUB = battleData.useSequenceUB;
            request.MasterSkillNodeLevels = group.teamSkill;
            request.RoleMastery = group.roleMastery;
            request.NeedOnceResult = true;
            request.LabyrinthEnhancedNodeIds = group.labyrinthEnhancedNodeIds;
            request.LabyrinthRelicIds = group.labyrinthRelicIds;
            request.LabyrinthAlphaRupee = group.labyrinthAlphaRupee;
            request.LabyrinthOwnedUnitsCount = group.labyrinthOwnedUnitsCount;
            request.LabyrinthOwnedUnitRoleCounts = group.labyrinthOwnedUnitRoleCounts;
            request.LabyrinthOwnedUnitTalentCounts = group.labyrinthOwnedUnitTalentCounts;
            request.PlayerList = settings.GetCurrentPlayerData().playrCharacters;
            request.SemanUBExecTimeList = battleData.SemanUBExecTimeList;
            request.SemanUBSequenceData = battleData.SemanUBSequenceData;
            request.Settings = settings.GetCurrentRandomData();
            request.TalentFullInfo = true;
            request.TalentSkillLevels = group.talentLevel;
            request.TalentSkillNodeLevels = group.talentSkill;
            request.ToMaxUnitAttr = false;
            request.UBExecTimeList = battleData.UBExecTimeList;
            this.request = JObject.FromObject(request);
            expectedDamageSeeds = null;
        }

        internal string FreezeStrictSwitchSetup(StrictSwitchBattleSetup setup)
        {
            request["StrictSwitchSetup"] = JObject.FromObject(setup);
            return request.ToString(Formatting.None);
        }

        public Task<BattleSimulationResponse[]> Simulate(int times)
        {
            return Send(new JArray(Enumerable.Range(0, times).Select(_ => request.DeepClone())), CancellationToken.None);
        }

        internal static IReadOnlyList<int> CreateStrictSeedSet(GuildRandomData settings, SemanOptimizationTarget target)
        {
            int? preferred = settings != null && settings.UseFixedRandomSeed ? settings.RandomSeed : (int?)null;
            return CreateSeedSet(preferred, target == SemanOptimizationTarget.ExpectedDamage ? ExpectedDamageSampleCount : 1);
        }

        internal IReadOnlyList<int> CreateStrictSeedSet(SemanOptimizationTarget target)
        {
            int? preferred = ConfiguredSeed(request["Settings"] as JObject);
            return CreateSeedSet(preferred, target == SemanOptimizationTarget.ExpectedDamage ? ExpectedDamageSampleCount : 1);
        }

        private static int? ConfiguredSeed(JObject settings) =>
            settings?.Value<bool>("UseFixedRandomSeed") == true ? settings.Value<int>("RandomSeed") : (int?)null;

        private static IReadOnlyList<int> CreateSeedSet(int? preferred, int count)
        {
            var seeds = new List<int>(count);
            var random = preferred.HasValue ? new System.Random(preferred.Value) : new System.Random();
            if (preferred.HasValue) seeds.Add(preferred.Value);
            while (seeds.Count < count)
            {
                int seed = random.Next();
                if (!seeds.Contains(seed)) seeds.Add(seed);
            }
            return seeds.AsReadOnly();
        }

        internal async Task<(double? Fitness, List<int> UbCounts)> SimulateSeman(
            List<List<int>> sequence, SemanOptimizationTarget target, int tpDemand, CancellationToken token)
        {
            var results = await EvaluateSeman(sequence, target, tpDemand, seeds: null, token: token).ConfigureAwait(false);
            var ubCounts = Enumerable.Range(0, 5).Select(lane => results.Max(result => result.SemanUBNum[lane])).ToList();
            return (results.Average(result => (double)result.OptimizationFitness.Value), ubCounts);
        }

        internal Task<BattleSimulationResponse[]> SimulateSemanDetailed(
            List<List<int>> sequence, SemanOptimizationTarget target, int tpDemand, IReadOnlyList<int> seeds, CancellationToken token)
        {
            return EvaluateSeman(sequence, target, tpDemand, seeds, token);
        }

        internal IReadOnlyList<int> GetExpectedDamageSeeds()
        {
            return LazyInitializer.EnsureInitialized(ref expectedDamageSeeds, ref expectedDamageSeedLock,
                () => CreateSeedSet(ConfiguredSeed(request["Settings"] as JObject), ExpectedDamageSampleCount));
        }

        private async Task<BattleSimulationResponse[]> EvaluateSeman(
            List<List<int>> sequence, SemanOptimizationTarget target, int tpDemand,
            IReadOnlyList<int> seeds, CancellationToken token)
        {
            bool capture = seeds != null;
            var candidate = CreateOptimizationRequest(target, tpDemand);
            candidate["SemanUBExecTimeList"] = JArray.FromObject(sequence);
            candidate["IsSemanMode"] = true;
            if (capture) candidate["CaptureStrictSwitchRun"] = true;
            candidate["NeedOnceResult"] = capture;

            if (!capture && target == SemanOptimizationTarget.ExpectedDamage)
                seeds = LazyInitializer.EnsureInitialized(ref expectedDamageSeeds, ref expectedDamageSeedLock,
                    () => CreateSeedSet(ConfiguredSeed(candidate["Settings"] as JObject), ExpectedDamageSampleCount));
            var requests = seeds == null ? new JArray(candidate) : WithFixedSeeds(candidate, seeds);

            var results = await Send(requests, token).ConfigureAwait(false);
            ValidateOptimizationResults(requests, results, semantic: true);
            return results;
        }

        internal async Task<BattleSimulationResponse[]> EvaluateOriginalStrictSwitches(
            IReadOnlyList<int> seeds, SemanOptimizationTarget target, int tpDemand, CancellationToken token)
        {
            var candidate = CreateOptimizationRequest(target, tpDemand);
            candidate["CaptureStrictSwitchRun"] = true;
            candidate["NeedOnceResult"] = true;
            var requests = WithFixedSeeds(candidate, seeds);
            var results = await Send(requests, token).ConfigureAwait(false);
            ValidateOptimizationResults(requests, results, semantic: false);
            return results;
        }

        internal async Task<BattleSimulationResponse[]> ReplayStrictSwitches(
            StrictSwitchInput input, IReadOnlyList<int> seeds, SemanOptimizationTarget target, int tpDemand, CancellationToken token,
            SemanticUbConversionOptions conversion = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));

            var candidate = CreateOptimizationRequest(target, tpDemand);
            candidate["IsSemanMode"] = false;
            candidate["UseSequenceUB"] = false;
            candidate.Remove("SemanUBSequenceData");
            candidate.Remove("SemanUBExecTimeList");
            candidate.Remove("UBExecTimeList");
            candidate["IsAutoMode"] = false;
            candidate["IsSetMode"] = false;
            candidate.Remove("SetToggles");
            candidate["RequireStrictSwitches"] = false;
            candidate["CaptureStrictSwitchRun"] = true;
            candidate["StrictSwitchInput"] = JObject.FromObject(input);
            candidate["NeedOnceResult"] = true;
            if (conversion != null)
                candidate["SemanticUbConversion"] = JObject.FromObject(conversion);

            var requests = WithFixedSeeds(candidate, seeds);
            var results = await Send(requests, token).ConfigureAwait(false);
            ValidateOptimizationResults(requests, results, semantic: false);
            if (conversion != null && results[0].SemanticUbConversion == null)
                throw new InvalidOperationException("脱机模拟未返回语义 UB 转换记录，请更新 server 程序。");
            return results;
        }

        private JObject CreateOptimizationRequest(SemanOptimizationTarget target, int tpDemand)
        {
            var candidate = (JObject)request.DeepClone();
            // Sample actual outcomes, not the server's symbolic expectation.
            candidate["OptimizationTarget"] = (int)(target == SemanOptimizationTarget.ExpectedDamage
                ? SemanOptimizationTarget.RealDamage : target);
            candidate["OptimizationTpDemand"] = tpDemand;
            candidate["RepeatCount"] = 1;
            return candidate;
        }

        private static JArray WithFixedSeeds(JObject candidate, IEnumerable<int> seeds)
        {
            var samples = new JArray();
            foreach (int seed in seeds)
            {
                var sample = (JObject)candidate.DeepClone();
                if (!(sample["Settings"] is JObject settings))
                {
                    settings = JObject.FromObject(new GuildRandomData());
                    sample["Settings"] = settings;
                }
                settings["UseFixedRandomSeed"] = true;
                settings["RandomSeed"] = seed;
                samples.Add(sample);
            }
            return samples;
        }

        private static void ValidateOptimizationResults(JArray requests, BattleSimulationResponse[] results, bool semantic)
        {
            if (requests.Count == 0 || results.Length != requests.Count)
                throw new InvalidOperationException("脱机模拟返回的结果数量不符。");

            for (int i = 0; i < results.Length; i++)
            {
                var result = results[i];
                var sample = (JObject)requests[i];
                if (result == null || !result.Success)
                    throw new InvalidOperationException(result?.Message ?? "脱机模拟未返回结果。");
                if (!result.OptimizationFitness.HasValue || (semantic && result.SemanUBNum?.Count != 5))
                    throw new InvalidOperationException("脱机模拟程序不支持自动优化，请更新 server 程序。");
                var settings = sample["Settings"] as JObject;
                int? seed = ConfiguredSeed(settings);
                if (seed.HasValue && (!result.HasCurrentSeed || result.CurrentSeed != seed.Value))
                    throw new InvalidOperationException("脱机模拟未返回匹配请求的随机种子。");
                if (sample.Value<bool>("CaptureStrictSwitchRun"))
                {
                    if (result.StrictSwitchRun == null || result.OnceResult == null)
                        throw new InvalidOperationException("脱机模拟缺少请求的无目押验证数据，请更新 server 程序。");
                    if (result.StrictSwitchRun.Version != StrictSwitchRun.ProtocolVersion)
                        throw new InvalidOperationException("脱机模拟的无目押验证协议版本不符，请更新 server 程序。");
                    if (!result.HasCurrentSeed || result.StrictSwitchRun.Seed != result.CurrentSeed)
                        throw new InvalidOperationException("脱机模拟验证数据的随机种子与单场结果不符。");
                }
            }
        }

        private async Task<BattleSimulationResponse[]> Send(JArray requests, CancellationToken token)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, taskToken))
            {
                var json = await server.Send(requests.ToString(Formatting.None), linked.Token).ConfigureAwait(false);
                var responses = JsonConvert.DeserializeObject<BattleSimulationResponse[]>(json)
                    ?? throw new InvalidOperationException("脱机模拟返回了空结果。");
                if (responses.Length != requests.Count)
                    throw new InvalidOperationException("脱机模拟返回的结果数量不符。");

                for (int i = 0; i < requests.Count; i++)
                {
                    var bossHpByEnemyId = requests[i]?["BossHpByEnemyId"] as JObject;
                    if (bossHpByEnemyId != null && bossHpByEnemyId.HasValues &&
                        responses[i]?.Success == true && !responses[i].SupportsBossHpByEnemyId)
                    {
                        throw new InvalidOperationException("当前脱机模拟服务端不支持 BossHpByEnemyId，请更新 server 程序后重试。");
                    }
                }

                return responses;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            // A task owns its requests, not the shared companion process.
            lifetime.Cancel();
            lifetime.Dispose();
        }

        internal async Task<JObject> StartServerOptimization(
            List<List<int>> allowedValues, List<List<int>> fixedPrefix, List<List<int>> initialSuffix,
            int populationMin, int populationMax, SemanOptimizationTarget target, int tpDemand,
            bool strictSwitches, bool lightweightSwitches, IReadOnlyList<int> seeds, int maxConcurrency,
            decimal? baselineDamageSum, int? baselineOperationRows, CancellationToken token)
        {
            var payload = new JObject
            {
                ["Template"] = request.DeepClone(),
                ["AllowedValues"] = JArray.FromObject(allowedValues),
                ["FixedPrefix"] = JArray.FromObject(fixedPrefix),
                ["InitialSuffix"] = JArray.FromObject(initialSuffix),
                ["PopulationMin"] = populationMin,
                ["PopulationMax"] = populationMax,
                ["Target"] = (int)target,
                ["TpDemand"] = tpDemand,
                ["StrictSwitches"] = strictSwitches,
                ["LightweightSwitches"] = lightweightSwitches,
                ["Seeds"] = seeds != null && seeds.Count > 0 ? JArray.FromObject(seeds) : new JArray(),
                ["MaxConcurrency"] = maxConcurrency,
                ["BaselineDamageSum"] = baselineDamageSum.HasValue ? (JToken)baselineDamageSum.Value : JValue.CreateNull(),
                ["BaselineOperationRows"] = baselineOperationRows.HasValue ? (JToken)baselineOperationRows.Value : JValue.CreateNull(),
            };
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, taskToken))
            {
                var json = await server.Send(payload.ToString(Formatting.None), linked.Token, "/optimize/jobs").ConfigureAwait(false);
                return JObject.Parse(json);
            }
        }

        internal async Task<JObject> PollServerOptimization(string jobId, CancellationToken token)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, taskToken))
            {
                var json = await server.SendRequest(HttpMethod.Get, $"/optimize/jobs/{jobId}", null, linked.Token).ConfigureAwait(false);
                return JObject.Parse(json);
            }
        }

        internal async Task<JArray> FetchServerPopulation(string jobId, CancellationToken token)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, taskToken))
            {
                var json = await server.SendRequest(HttpMethod.Get, $"/optimize/jobs/{jobId}/population", null, linked.Token).ConfigureAwait(false);
                return JArray.Parse(json);
            }
        }

        internal static async Task<JArray> TryFetchServerPopulationAsync(string jobId, TimeSpan timeout)
        {
            if (string.IsNullOrEmpty(jobId)) return null;
            var session = OfflineServerManager.TryGetCurrent();
            if (session == null) return null;
            using (var cts = new CancellationTokenSource(timeout))
            {
                var json = await session.SendRequest(HttpMethod.Get, $"/optimize/jobs/{jobId}/population", null, cts.Token).ConfigureAwait(false);
                return JArray.Parse(json);
            }
        }

        internal async Task UpdateServerOptimizationBaseline(
            string jobId, decimal? baselineDamageSum, int? baselineOperationRows, CancellationToken token)
        {
            if (string.IsNullOrEmpty(jobId)) return;
            var payload = new JObject
            {
                ["BaselineDamageSum"] = baselineDamageSum.HasValue ? (JToken)baselineDamageSum.Value : JValue.CreateNull(),
                ["BaselineOperationRows"] = baselineOperationRows.HasValue ? (JToken)baselineOperationRows.Value : JValue.CreateNull(),
            };
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, taskToken))
            {
                await server.Send(payload.ToString(Formatting.None), linked.Token, $"/optimize/jobs/{jobId}/baseline").ConfigureAwait(false);
            }
        }

        internal void StopServerOptimization(string jobId)
        {
            if (string.IsNullOrEmpty(jobId)) return;
            var capturedServer = server;
            Task.Run(async () =>
            {
                try
                {
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                        await capturedServer.SendRequest(HttpMethod.Delete, $"/optimize/jobs/{jobId}", null, timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            });
        }
    }
}
