using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeneticSharp.Domain;
using GeneticSharp.Domain.Chromosomes;
using GeneticSharp.Domain.Crossovers;
using GeneticSharp.Domain.Fitnesses;
using GeneticSharp.Domain.Mutations;
using GeneticSharp.Domain.Populations;
using GeneticSharp.Domain.Randomizations;
using GeneticSharp.Domain.Selections;
using GeneticSharp.Domain.Terminations;
using GeneticSharp.Infrastructure.Framework.Threading;
using PCRCaculator;
using PCRCaculator.Guild;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using ExcelHelper;
namespace Elements.Battle
{

    public class SemanUBMagicAtkFitness : SemanUBFitness
    {
        int tp = 0;
        public SemanUBMagicAtkFitness(int tp)
        {
            this.tp = tp;
        }
        override public long GetFitness()
        {
            List<UnitCtrl> playerUnits = MyGameCtrl.Instance.playerUnitCtrl.Take(5).ToList();
            float totalMagicAtk = playerUnits.Select(unit => (float)unit.MagicStr).Sum();
            bool ok = playerUnits.Where(unit => unit.EnergyRecoveryRate < tp).Count() == 0;
            long tpSum = playerUnits.Select(unit => unit.EnergyRecoveryRate).Sum();
            return (long)totalMagicAtk * (ok ? 1 : 0) + tpSum;
        }
    }
    public class SemanUBPhysicAtkFitness : SemanUBFitness
    {
        int tp = 0;
        public SemanUBPhysicAtkFitness(int tp)
        {
            this.tp = tp;
        }
        override public long GetFitness()
        {
            List<UnitCtrl> playerUnits = MyGameCtrl.Instance.playerUnitCtrl;
            float totalPhysicAtk = playerUnits.Select(unit => (float)unit.Atk).Sum();
            bool ok = playerUnits.Where(unit => unit.EnergyRecoveryRate < tp).Count() == 0;
            long tpSum = playerUnits.Select(unit => unit.EnergyRecoveryRate).Sum();
            return (long)totalPhysicAtk * (ok ? 1 : 0) + tpSum;
        }
    }
    public class SemanUBExpectDamageFitness : SemanUBFitness
    {
        override public long GetFitness()
        {
            long damage = GuildCalculator.Instance.GetTotalDamageExpect();
            if (BattleManager.Instance.battleResult == eBattleResult.WIN)
            {
                damage = (long)(BattleManager.Instance.BattleLeftTime * 1000000000);
            }
            return damage;
        }
    }
    public class SemanUBRealDamageFitness : SemanUBFitness
    {
        override public long GetFitness()
        {
            long damage = GuildCalculator.Instance.GetTotalDamage();
            if (BattleManager.Instance.battleResult == eBattleResult.WIN)
            {
                damage = (long)(BattleManager.Instance.BattleLeftTime * 1000000000);
            }
            return damage;
        }
    }
    abstract public class SemanUBFitness : IFitness
    {
        abstract public long GetFitness();
        public Func<List<List<int>>, (double? Fitness, List<int> UbCounts)> RemoteEvaluation;
        public bool RequireStrictSwitches;
        internal GuildStrictSwitchSession StrictSession;
        internal bool KeepSwitchCandidates;
        public CancellationToken CancellationToken;
        public double Evaluate(IChromosome chromosome)
        {
            var candidate = (SemanUBChromosome)chromosome;
            var semanUb = candidate.FullSequence();
            CancellationToken.ThrowIfCancellationRequested();
            List<int> counts;
            double? damage;
            if (StrictSession != null)
            {
                var runs = StrictSession.Evaluate(semanUb, CancellationToken).GetAwaiter().GetResult();
                var windows = GuildStrictSwitchSolver.Evaluate(StrictSession.Seeds, runs.Select(run => run.StrictSwitchRun).ToArray());
                if (windows.Status == GuildStrictSwitchStatus.Error) throw new InvalidOperationException(windows.Error);
                candidate.SwitchCandidate = KeepSwitchCandidates && windows.Input != null
                    ? new GuildSwitchCandidate(windows, runs) { SemanticLanes = semanUb } : null;
                counts = Enumerable.Range(0, 5).Select(slot => runs.Max(run => run.SemanUBNum[slot])).ToList();
                damage = windows.Status == GuildStrictSwitchStatus.WindowFeasible
                    ? runs.Average(run => (double)run.OptimizationFitness.Value) : (double?)null;
            }
            else if (RemoteEvaluation != null)
            {
                var response = RemoteEvaluation(semanUb);
                CancellationToken.ThrowIfCancellationRequested();
                counts = response.UbCounts;
                damage = response.Fitness;
            }
            else
            {
                var mainManager = MainManager.Instance;
                mainManager.GuildBattleData.SemanUBExecTimeList = semanUb;
                mainManager.GuildBattleData.skipping = true;
                MyGameCtrl.Instance.isGAEvaluateFinished = false;
                UnityMainThreadDispatcher.Instance().Enqueue(() =>
                {
                    if (CancellationToken.IsCancellationRequested) return;
                    MyGameCtrl.Instance.ReStart();
                });
                while (!MyGameCtrl.Instance.isGAEvaluateFinished)
                {
                    CancellationToken.ThrowIfCancellationRequested();
                    Thread.Sleep(100);
                }
                counts = BattleManager.Instance.semanubmanager.UBNums;
                damage = GetFitness();
            }
            var UBNums = counts.Select((x, i) => Math.Max(0, x - candidate.FixedPrefix[i].Count)).ToList();
            for (int i = 0; i < semanUb.Count; i++)
            {
                var gene = (List<int>)chromosome.GetGene(i).Value;
                if (gene.Count > UBNums[i]) continue;
                // Cloned candidates can share their gene lists.
                var extended = new List<int>(gene);
                while (extended.Count <= UBNums[i]) extended.Add(0);
                chromosome.ReplaceGene(i, new Gene(extended));
            }
            candidate.UbNums = UBNums;
            var owner = GAUBOptimization.instance;
            UnityMainThreadDispatcher.Instance().Enqueue(() =>
            {
                if (owner != null && !CancellationToken.IsCancellationRequested)
                    owner.damageText.text = damage?.ToString("N0") ?? "不符合无目押";
            });
            candidate.totalDamage = damage;
            return damage ?? -1d;
        }
    }


    public class SemanUBChromosome : ChromosomeBase
    {
        public static List<List<int>> useValue = new List<List<int>>();

        public static readonly int[][] autoValue = new int[][]
        {
            new int[] {
                10900,
            },
            new int[] {
                11900,
            },
            new int[] {
                12900,
            },
            new int[] {
                13900,
            },
            new int[] {
                14900,
            },
        };
        public static readonly int[][] setValue = new int[][]
        {
            new int[] {
                0, 11100, 12100, 13100, 14100, 15100, 
            },
            new int[] {
                0, 10100, 12100, 13100, 14100, 15100, 
            },
            new int[] {
                0, 10100, 11100, 13100, 14100, 15100, 
            },
            new int[] {
                0, 10100, 11100, 12100, 14100, 15100, 
            },
            new int[] {
                0, 10100, 11100, 12100, 13100, 15100, 
            },
        };

        public static readonly int[][] ownSkillValue = new int[][]
        {
            new int[] {
                    10000, 10200, 10300, 10010, 10210, 10310, 10220, 10320,
            },
            new int[] {
                    11000, 11200, 11300, 11010, 11210, 11310, 11220, 11320,
            },
            new int[] {
                    12000, 12200, 12300, 12010, 12210, 12310, 12220, 12320,
            },
            new int[] {
                    13000, 13200, 13300, 13010, 13210, 13310, 13220, 13320,
            },
            new int[] {
                    14000, 14200, 14300, 14010, 14210, 14310, 14220, 14320,
            },
        };
        public static readonly int[][] otherSkillValue = new int[][]
        {
            new int[] {
                    11000, 11200, 11300, 11010, 11210, 11310,
                    12000, 12200, 12300, 12010, 12210, 12310,
                    13000, 13200, 13300, 13010, 13210, 13310,
                    14000, 14200, 14300, 14010, 14210, 14310,
                    15000, 15200, 15300, 15010, 15210, 15310,
            },
            new int[] {
                    10000, 10200, 10300, 10010, 10210, 10310,
                    12000, 12200, 12300, 12010, 12210, 12310,
                    13000, 13200, 13300, 13010, 13210, 13310,
                    14000, 14200, 14300, 14010, 14210, 14310,
                    15000, 15200, 15300, 15010, 15210, 15310,
            },
            new int[] {
                    10000, 10200, 10300, 10010, 10210, 10310,
                    11000, 11200, 11300, 11010, 11210, 11310,
                    13000, 13200, 13300, 13010, 13210, 13310,
                    14000, 14200, 14300, 14010, 14210, 14310,
                    15000, 15200, 15300, 15010, 15210, 15310,
            },
            new int[] {
                    10000, 10200, 10300, 10010, 10210, 10310,
                    11000, 11200, 11300, 11010, 11210, 11310,
                    12000, 12200, 12300, 12010, 12210, 12310,
                    14000, 14200, 14300, 14010, 14210, 14310,
                    15000, 15200, 15300, 15010, 15210, 15310,
            },
            new int[] {
                    10000, 10200, 10300, 10010, 10210, 10310,
                    11000, 11200, 11300, 11010, 11210, 11310,
                    12000, 12200, 12300, 12010, 12210, 12310,
                    13000, 13200, 13300, 13010, 13210, 13310,
                    15000, 15200, 15300, 15010, 15210, 15310,
            },
        };

        private readonly int UBNum = 0;
        public double? totalDamage; // No score until this candidate passes the requested constraints.
        internal GuildSwitchCandidate SwitchCandidate;
        internal bool PendingReevaluation;

        public List<int> UbNums = new List<int>();

        internal List<List<int>> FixedPrefix { get; }

        public SemanUBChromosome(int ubNum) : this(ubNum, GAUBOptimization.fixPreGenes) { }

        private SemanUBChromosome(int ubNum, List<List<int>> prefix) : base(5)
        {
            FixedPrefix = prefix;
            UBNum = ubNum;
            CreateGenes();
        }

        private static readonly List<int> reusableList = new List<int>();

        public override Gene GenerateGene(int geneIndex)
        {
            var random = RandomizationProvider.Current;
            var listIndex = useValue[geneIndex];
            reusableList.Clear();
            for (int i = 0; i < UBNum; i++)
            {
                reusableList.Add(listIndex[random.GetInt(0, listIndex.Count)]);
            }
            return new Gene(new List<int>(reusableList));
        }

        internal List<List<int>> FullSequence() => GetGenes().Select((gene, slot) =>
            FixedPrefix[slot].Concat((List<int>)gene.Value).ToList()).ToList();

        public override IChromosome CreateNew()
        {
            return new SemanUBChromosome(UBNum, FixedPrefix);
        }

        protected override void CreateGenes()
        {
            for (int i = 0; i < Length; i++)
            {
                ReplaceGene(i, GenerateGene(i));
            }
            UbNums = new List<int> { 0, 0, 0, 0, 0 };
        }

        public override IChromosome Clone()
        {
            var clone = base.Clone() as SemanUBChromosome;
            clone.totalDamage = totalDamage;
            clone.SwitchCandidate = SwitchCandidate;
            clone.PendingReevaluation = PendingReevaluation;
            clone.UbNums = new List<int>(UbNums);
            return clone;
        }
    }

    public class SemanUBCrossover : CrossoverBase
    {
        public SemanUBCrossover() : base(2, 1)
        {
        }

        protected override IList<IChromosome> PerformCross(IList<IChromosome> parents)
        {
            var parent1 = parents[0] as SemanUBChromosome;
            var parent2 = parents[1] as SemanUBChromosome;

            var child = parent1.CreateNew() as SemanUBChromosome;

            var totalDamage1 = parent1.totalDamage.GetValueOrDefault();
            var totalDamage2 = parent2.totalDamage.GetValueOrDefault();
            var sum = totalDamage1 + totalDamage2;
            var firstParentChance = sum > 0 ? totalDamage1 / sum : 0.5;
            var random = RandomizationProvider.Current;

            for (int i = 0; i < parent1.Length; i++)
            {
                var gene1 = parent1.GetGene(i).Value as List<int>;
                var gene2 = parent2.GetGene(i).Value as List<int>;

                var newGene = new List<int>();
                int minLength = Math.Min(parent1.UbNums[i] + 1, parent2.UbNums[i] + 1);

                int prefix = random.GetInt(0, minLength);
                for (int j = 0; j < prefix; j++)
                {
                    newGene.Add(totalDamage1 > totalDamage2 ? gene1[j] : gene2[j]);
                }

                for (int j = prefix; j < minLength; j++)
                {
                    var probability = random.GetDouble();
                    newGene.Add(probability < firstParentChance ? gene1[j] : gene2[j]);
                }

                child.UbNums[i] = minLength - 1;
                child.ReplaceGene(i, new Gene(newGene));
            }

            return new List<IChromosome> { child };
        }
    }

    public class SemanUBMutation : MutationBase
    {
        protected override void PerformMutate(IChromosome chromosome, float probability)
        {
            var semanChromosome = chromosome as SemanUBChromosome;
            var random = RandomizationProvider.Current;

            for (int i = 0; i < semanChromosome.Length; i++)
            {
                var gene = semanChromosome.GetGene(i).Value as List<int>;
                var listIndex = SemanUBChromosome.useValue[i];

                if (random.GetDouble() < 0.5)
                {
                    int pos = random.GetInt(0, semanChromosome.UbNums[i] + 1);
                    // Cloned chromosomes can share the original list and its cached fitness.
                    var mutated = new List<int>(gene);
                    mutated[pos] = listIndex[random.GetInt(0, listIndex.Count)];
                    semanChromosome.ReplaceGene(i, new Gene(mutated));
                    semanChromosome.totalDamage = null;
                }

            }
        }

    }

    public class SemanPopulation : Population
    {
        private IList<IChromosome> m_preloadChromosome;

        public SemanPopulation(int minSize, int maxSize, IList<IChromosome> preloadChromosomes)
            : base(minSize, maxSize, preloadChromosomes.FirstOrDefault())
        {
            m_preloadChromosome = preloadChromosomes;
        }

        public override void CreateInitialGeneration()
        {
            Generations = new List<Generation>();
            GenerationsNumber = 0;

            foreach (var c in m_preloadChromosome)
            {
                c.ValidateGenes();
            }

            while (m_preloadChromosome.Count < MinSize)
            {
                var c = m_preloadChromosome[0].CreateNew();
                c.ValidateGenes();
                m_preloadChromosome.Add(c);
            }

            CreateNewGeneration(m_preloadChromosome);
        }

        public override void CreateNewGeneration(IList<IChromosome> chromosomes)
        {
            if (chromosomes != null)
            {
                for (int i = 0; i < chromosomes.Count; i++)
                {
                    if (chromosomes[i] is SemanUBChromosome chr && chr.PendingReevaluation)
                    {
                        chr.Fitness = null;
                        chr.PendingReevaluation = false;
                    }
                }
            }
            base.CreateNewGeneration(chromosomes);
        }
    }
    public class SemanUBOperatorsStrategy : IOperatorsStrategy 
    {
        public IList<IChromosome> Cross(IPopulation population, ICrossover crossover, float crossoverProbability, IList<IChromosome> parents)
        {
            var minSize = population.MinSize;
            var offspring = new List<IChromosome>(minSize);

            for (int i = 0; i < minSize; i += crossover.ParentsNumber)
            {

            }

            return offspring;
        }

        public void Mutate(IMutation mutation, float mutationProbability, IList<IChromosome> chromosomes)
        {
            for (int i = 0; i < chromosomes.Count; i++)
            {
                mutation.Mutate(chromosomes[i], mutationProbability);
            }
        }
    }


    public class GAUBOptimization : MonoBehaviour
    {
        static public List<List<int>> fixPreGenes = new List<List<int>>();
        private sealed class SemanticBest
        {
            internal readonly double Score;
            internal readonly List<List<int>> Lanes;
            internal SemanticBest(SemanUBChromosome chromosome)
            {
                Score = chromosome.totalDamage.Value;
                Lanes = chromosome.FullSequence();
            }
            internal SemanticBest(double score, List<List<int>> lanes)
            {
                Score = score;
                Lanes = lanes;
            }
        }

        private volatile SemanticBest bestSemantic;
        private List<List<int>> savedLanes;
        private volatile VerifiedGuildSwitch lightRecommendation;
        private bool lightweightRun;
        private Task finishTask;
        private GuildStrictSwitchSession strictSession;
        private GeneticAlgorithm ga;
        private Thread gaThread;
        private CancellationTokenSource runCancellation;
        private RemoteSimulator remoteSimulator;
        private volatile string activeServerJobId;
        private volatile string lastServerJobId;
        private volatile bool lastRunOffline;
        private volatile bool lastRunStrict;
        private volatile int serverGeneration;
        private readonly object serverPopLock = new object();
        private List<(List<List<int>> Full, List<List<int>> Suffix, double? Fitness)> cachedServerPopulation;
        private int cachedServerPopulationGeneration;
        public Text bestDamageText;
        public Text GenerationsNumberText;
        public List<Text> bestGenesTexts;
        public Text historyTexts;
        public Text damageText;

        public InputField populationMin;
        public InputField populationMax;
        public InputField ubDelay;
        public InputField tpDemand;
        public List<InputField> fixUb;
        public List<TMP_InputField> DIYSemanUb;
        public Toggle useRemote;
        private Toggle strictSwitches, lightweightSwitches;
        private Toggle cpuLightToggle, cpuBalancedToggle, cpuFullToggle;
        private InputField cpuCoreInput;
        private int maxCpuCores;
        private const string CpuCoresPrefKey = "PCR_OPT_CPU_CORES";
        public Toggle considerSet;
        public Toggle considerAuto;
        public Toggle considerSkill;
        public Toggle considerAll;
        public ToggleGroup fitnessToggleGroup;
        public Toggle considerRealDamage;
        public Toggle considerExpectDamage;
        public Toggle considerPhysicAtk;
        public Toggle considerMagicAtk;
        public GameObject GAInfoPrefab;

        static public GAUBOptimization instance;

        private void Awake()
        {
            instance = this;
            AddOptimizationToggles();
        }

        private readonly Vector3[] panelCorners = new Vector3[4];
        private RectTransform layoutContent;
        private Canvas layoutCanvas;

        private void RefreshPanelLayout()
        {
            // The scene also owns a GA component; only a UI instance has panel inputs.
            if (populationMin == null)
                return;
            if (layoutContent == null)
                layoutContent = transform.Find("Layout.Content") as RectTransform;
            if (layoutContent == null)
                return;
            if (layoutCanvas == null)
                layoutCanvas = GetComponentInParent<Canvas>();
            var panel = (RectTransform)transform;
            var content = layoutContent;
            var canvas = layoutCanvas;
            var corners = panelCorners;
            var parent = panel.parent as UnityEngine.RectTransform;
            if (parent == null || canvas == null) return;
            var canvasRect = (UnityEngine.RectTransform)canvas.rootCanvas.transform;
            canvasRect.GetWorldCorners(corners);
            var min = (UnityEngine.Vector2)parent.InverseTransformPoint(corners[0]);
            var max = (UnityEngine.Vector2)parent.InverseTransformPoint(corners[2]);
            panel.anchorMin = UnityEngine.Vector2.zero;
            panel.anchorMax = UnityEngine.Vector2.one;
            panel.localScale = UnityEngine.Vector3.one;
            panel.offsetMin = min - parent.rect.min;
            panel.offsetMax = max - parent.rect.max;
            var size = panel.rect.size;
            if (size.x <= 0 || size.y <= 0) return;
            // Keep the settings and history usable when the Canvas becomes short or narrow.
            var scale = UnityEngine.Mathf.Min(1f, size.x / 1000f, size.y / 640f);
            content.anchorMin = content.anchorMax = new UnityEngine.Vector2(.5f, .5f);
            content.pivot = new UnityEngine.Vector2(.5f, .5f);
            content.anchoredPosition = UnityEngine.Vector2.zero;
            content.sizeDelta = size / scale;
            content.localScale = new UnityEngine.Vector3(scale, scale, 1);
        }

        private void AddOptimizationToggles()
        {
            if (populationMin == null || considerSet == null) return;
            var setRect = (RectTransform)considerSet.transform;
            Toggle AddToggle(string id, string label, Vector2 position)
            {
                var toggle = Instantiate(considerSet, setRect.parent, false);
                toggle.name = id;
                toggle.group = null;
                toggle.onValueChanged = new Toggle.ToggleEvent();
                toggle.isOn = true;
                ((RectTransform)toggle.transform).anchoredPosition = position;
                toggle.GetComponentInChildren<Text>().text = label;
                return toggle;
            }
            if (useRemote == null) useRemote = AddToggle("useRemote", "脱机优化", new Vector2(-306, -488));
            var remoteRect = (RectTransform)useRemote.transform;
            remoteRect.sizeDelta = new Vector2(setRect.sizeDelta.x, remoteRect.sizeDelta.y);
            var nextRow = Vector2.down * 32;
            strictSwitches = AddToggle("strictSwitches", "无目押", setRect.anchoredPosition + Vector2.up * 30);

            var rightCol = new Vector2(setRect.anchoredPosition.x, remoteRect.anchoredPosition.y);
            lightweightSwitches = AddToggle("lightweightSwitches", "开关轴轻量化", rightCol);
            lightweightSwitches.SetIsOnWithoutNotify(false);

            maxCpuCores = Math.Max(1, Environment.ProcessorCount);
            int lightCores = Math.Max(1, (int)Math.Round(maxCpuCores * 0.25));
            int balancedCores = Math.Max(1, (int)Math.Round(maxCpuCores * 0.60));
            int fullCores = maxCpuCores;
            int initialCores = Math.Max(1, Math.Min(maxCpuCores, PlayerPrefs.GetInt(CpuCoresPrefKey, balancedCores)));

            var row2Left = remoteRect.anchoredPosition + nextRow;
            var row3Left = remoteRect.anchoredPosition + nextRow * 2;
            float presetStep = 90f;
            Toggle AddPresetToggle(string id, string label, Vector2 position)
            {
                var toggle = AddToggle(id, label, position);
                var rect = (RectTransform)toggle.transform;
                rect.sizeDelta = new Vector2(84, setRect.sizeDelta.y);
                toggle.SetIsOnWithoutNotify(false);
                return toggle;
            }

            cpuLightToggle = AddPresetToggle("cpuLight", "轻度", row2Left);
            cpuBalancedToggle = AddPresetToggle("cpuBalanced", "均衡", row2Left + Vector2.right * presetStep);
            cpuFullToggle = AddPresetToggle("cpuFull", "全速", row2Left + Vector2.right * (presetStep * 2));
            var cpuGroup = cpuLightToggle.gameObject.AddComponent<ToggleGroup>();
            cpuGroup.allowSwitchOff = true;
            cpuLightToggle.group = cpuBalancedToggle.group = cpuFullToggle.group = cpuGroup;

            var labelObj = new GameObject("cpuCoresLabel", typeof(RectTransform));
            labelObj.transform.SetParent(setRect.parent, false);
            var labelRect = (RectTransform)labelObj.transform;
            var templateText = considerSet.GetComponentInChildren<Text>();
            labelRect.anchorMin = labelRect.anchorMax = remoteRect.anchorMin;
            labelRect.pivot = remoteRect.pivot;
            labelRect.sizeDelta = new Vector2(setRect.sizeDelta.x, setRect.sizeDelta.y);
            labelRect.anchoredPosition = row3Left;
            var labelText = labelObj.AddComponent<Text>();
            labelText.font = templateText.font;
            labelText.fontSize = templateText.fontSize;
            labelText.color = templateText.color;
            labelText.alignment = TextAnchor.MiddleLeft;
            labelText.text = $"使用核数 (1-{maxCpuCores})";

            cpuCoreInput = Instantiate(populationMin, setRect.parent, false);
            cpuCoreInput.name = "cpuCoreInput";
            cpuCoreInput.onValueChanged = new InputField.OnChangeEvent();
            cpuCoreInput.onEndEdit = new InputField.EndEditEvent();
            var inputRect = (RectTransform)cpuCoreInput.transform;
            var maxInputRect = populationMax != null ? (RectTransform)populationMax.transform : (RectTransform)populationMin.transform;
            inputRect.anchorMin = maxInputRect.anchorMin;
            inputRect.anchorMax = maxInputRect.anchorMax;
            inputRect.pivot = maxInputRect.pivot;
            inputRect.sizeDelta = new Vector2(maxInputRect.sizeDelta.x, Math.Max(26f, setRect.sizeDelta.y));
            inputRect.anchoredPosition = new Vector2(maxInputRect.anchoredPosition.x, row3Left.y);
            cpuCoreInput.contentType = InputField.ContentType.IntegerNumber;

            void SyncPresetToggles(int value)
            {
                cpuLightToggle.SetIsOnWithoutNotify(value == lightCores);
                cpuBalancedToggle.SetIsOnWithoutNotify(value == balancedCores && value != lightCores);
                cpuFullToggle.SetIsOnWithoutNotify(value == fullCores && value != balancedCores && value != lightCores);
            }

            void ApplyCores(int value)
            {
                int clamped = Math.Max(1, Math.Min(maxCpuCores, value));
                cpuCoreInput.SetTextWithoutNotify(clamped.ToString());
                SyncPresetToggles(clamped);
                PlayerPrefs.SetInt(CpuCoresPrefKey, clamped);
            }

            cpuLightToggle.onValueChanged.AddListener(on => { if (on) ApplyCores(lightCores); });
            cpuBalancedToggle.onValueChanged.AddListener(on => { if (on) ApplyCores(balancedCores); });
            cpuFullToggle.onValueChanged.AddListener(on => { if (on) ApplyCores(fullCores); });
            cpuCoreInput.onEndEdit.AddListener(text =>
            {
                int parsed = int.TryParse(text, out var v) ? v : balancedCores;
                ApplyCores(parsed);
            });
            ApplyCores(initialCores);
            RefreshOptimizationToggles();
        }

        private int ParseInt(InputField inputField, int defaultValue)
        {
            int ret = string.IsNullOrEmpty(inputField.text) ? defaultValue : int.Parse(inputField.text);
            inputField.text = ret.ToString();
            return ret;
        }

        public void Show()
        {
            if (!MyGameCtrl.Instance.IsSemanMode)
            {
                MainManager.Instance.WindowMessage("仅在语义UB模式下可用");
                return;
            }
            GameObject a = Instantiate(GAInfoPrefab);
            a.transform.SetParent(BaseBackManager.Instance.latestUIback.transform, false);
            var gaubOptimization = a.GetComponent<GAUBOptimization>();
            if (gaubOptimization != null && gaubOptimization.bestGenesTexts != null && gaubOptimization.bestGenesTexts.Count > 0)
            {
                var lanes = GuildManager.StaticsettingData.GetCurrentPlayerGroup().SemanUBExecTimeData;
                for (int i = 0; i < 5; i++)
                {
                    var raw = lanes?.ElementAtOrDefault(i) ?? new List<int>();
                    gaubOptimization.bestGenesTexts[i].text = string.Join("\n", raw);
                }
            }
            bool asmExportEnabled = ExcelHelper.ExcelHelper.AsmExportEnabled;
            gaubOptimization.ubDelay.SetActive(asmExportEnabled);
            gaubOptimization.considerSkill.SetActive(asmExportEnabled);
            gaubOptimization.considerAll.SetActive(asmExportEnabled);
        }
        public async void Exit()
        {
            await (finishTask ??= FinishRun());
            if (this != null) Destroy(gameObject);
        }

        private void RefreshOptimizationToggles()
        {
            if (strictSwitches == null) return;
            bool editable = finishTask?.IsCompleted != false && (gaThread == null || !gaThread.IsAlive);
            useRemote.interactable = strictSwitches.interactable = lightweightSwitches.interactable = editable;
            bool cpuEditable = editable && useRemote.isOn;
            if (cpuLightToggle != null)
                cpuLightToggle.interactable = cpuBalancedToggle.interactable = cpuFullToggle.interactable = cpuEditable;
            if (cpuCoreInput != null)
                cpuCoreInput.interactable = cpuEditable;
        }

        public void Update()
        {
            RefreshPanelLayout();
            RefreshOptimizationToggles();
            if (activeServerJobId != null)
            {
                GenerationsNumberText.text = serverGeneration.ToString();
                return;
            }
            if (ga == null || !ga.IsRunning)
            {
                return;
            }
            GenerationsNumberText.text = ga.GenerationsNumber.ToString();
        }

        public void Run()
        {
            StartOptimization(useRemote != null && useRemote.isOn);
        }

        private void StartOptimization(bool offline)
        {
            if (finishTask?.IsCompleted == false || (gaThread != null && gaThread.IsAlive))
            {
                MainManager.Instance.WindowMessage("优化正在运行或回填，请稍后重试。");
                return;
            }
            try
            {
                Run(offline);
            }
            catch (Exception ex)
            {
                StopRun();
                UnityEngine.Debug.LogException(ex);
                MainManager.Instance.WindowMessage("无法启动优化：" + ex.Message);
            }
        }

        private void Run(bool offline)
        {
            for (int i = 0; i < 5; i++)
            {
                if (SemanUBChromosome.useValue.Count <= i)
                {
                    SemanUBChromosome.useValue.Add(new List<int>());
                }
                else
                {
                    SemanUBChromosome.useValue[i].Clear();
                }
                if (considerSet.isOn)
                {
                    SemanUBChromosome.useValue[i].AddRange(SemanUBChromosome.setValue[i]);
                }
                if (considerAuto.isOn)
                {
                    SemanUBChromosome.useValue[i].AddRange(SemanUBChromosome.autoValue[i]);
                }
                if (considerSkill.isOn)
                {
                    SemanUBChromosome.useValue[i].AddRange(SemanUBChromosome.ownSkillValue[i]);
                }
                if (considerAll.isOn)
                {
                    SemanUBChromosome.useValue[i].AddRange(SemanUBChromosome.otherSkillValue[i]);
                }
                int dealy = ParseInt(ubDelay, 0);
                for (int j = 1; j <= dealy; j++)
                {
                    SemanUBChromosome.useValue[i].Add(j);
                }
                if (!string.IsNullOrWhiteSpace(DIYSemanUb[i].text))
                {
                    var DIYSemanUbList = DIYSemanUb[i].text.Split('\n')
                        .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => int.Parse(x)).ToList();
                    SemanUBChromosome.useValue[i].AddRange(DIYSemanUbList);
                }
                if (SemanUBChromosome.useValue[i].Count == 0)
                    throw new ArgumentException("请为每个角色选择至少一种 UB 条件。");
            }
            var populationMinValue = ParseInt(populationMin, 50);
            var populationMaxValue = ParseInt(populationMax, 1000);

            bool strict = strictSwitches.isOn;
            bool lightweight = lightweightRun = lightweightSwitches.isOn;
            var runGroup = GuildManager.StaticsettingData.GetCurrentPlayerGroup();
            bestSemantic = null;
            savedLanes = null;
            lightRecommendation = null;
            finishTask = null;
            strictSession = null;
            if (strict)
                foreach (var column in bestGenesTexts) column.text = "";
            bestDamageText.text = lightweight ? "暂无可用开关轴" : strict ? "暂无无目押" : "0";
            historyTexts.text = "";
            var selection = new EliteSelection();
            var crossover = new SemanUBCrossover();
            var mutation = new SemanUBMutation();
            SemanUBFitness fitness = null;
            SemanOptimizationTarget target = SemanOptimizationTarget.None;
            var tpDemandValue = considerPhysicAtk.isOn || considerMagicAtk.isOn
                ? ParseInt(tpDemand, 0) : 0;
            if (considerRealDamage.isOn)
            {
                fitness = new SemanUBRealDamageFitness();
                target = SemanOptimizationTarget.RealDamage;
            }
            else if (considerExpectDamage.isOn)
            {
                fitness = new SemanUBExpectDamageFitness();
                target = SemanOptimizationTarget.ExpectedDamage;
            }
            else if (considerPhysicAtk.isOn)
            {
                fitness = new SemanUBPhysicAtkFitness(tpDemandValue);
                target = SemanOptimizationTarget.PhysicalAttack;
            }
            else if (considerMagicAtk.isOn)
            {
                fitness = new SemanUBMagicAtkFitness(tpDemandValue);
                target = SemanOptimizationTarget.MagicAttack;
            }
            if (fitness == null)
                throw new ArgumentException("请选择优化目标。");
            if (lightweight && (!strict || target != SemanOptimizationTarget.RealDamage && target != SemanOptimizationTarget.ExpectedDamage))
                throw new ArgumentException("开关轴轻量化需要开启无目押并选择实际/蓝字伤害。");
            var prefix = new List<List<int>>(5);
            var suffix = new List<List<int>>(5);
            for (int i = 0; i < 5; i++)
            {
                var raw = runGroup.SemanUBExecTimeData?.ElementAtOrDefault(i) ?? new List<int>();
                fixUb[i].text = Math.Max(0, Math.Min(ParseInt(fixUb[i], 0), raw.Count)).ToString();
                int fixNum = int.Parse(fixUb[i].text);
                prefix.Add(raw.Take(fixNum).ToList());
                suffix.Add(raw.Skip(fixNum).ToList());
            }
            fixPreGenes = prefix;
            runCancellation?.Dispose();
            runCancellation = new CancellationTokenSource();
            var cancellation = runCancellation;
            fitness.CancellationToken = cancellation.Token;
            fitness.RequireStrictSwitches = strict;
            fitness.KeepSwitchCandidates = lightweight;
            lastRunOffline = offline;
            lastRunStrict = strict;
            lastServerJobId = null;
            serverGeneration = 0;
            lock (serverPopLock)
            {
                cachedServerPopulation = null;
                cachedServerPopulationGeneration = 0;
            }
            if (offline)
            {
                remoteSimulator = new RemoteSimulator();
                remoteSimulator.CreateRequest(MainManager.Instance.GuildBattleData);
                ga = null;
            }
            if (strict)
            {
                Func<long> rawFitness = target == SemanOptimizationTarget.ExpectedDamage
                    ? (Func<long>)new SemanUBRealDamageFitness().GetFitness : fitness.GetFitness;
                strictSession = fitness.StrictSession = new GuildStrictSwitchSession(MyGameCtrl.Instance, target,
                    tpDemandValue, true, remoteSimulator, rawFitness);
            }
            var switchSession = strictSession;
            var retention = lightweight ? new GuildSwitchRetention(switchSession) : null;
            MyGameCtrl.Instance.IsGAUbMode = true;
            if (!offline)
            {
                var allSetChr = new SemanUBChromosome(2);
                var curChr = (SemanUBChromosome)allSetChr.CreateNew();
                for (int i = 0; i < 5; i++)
                {
                    allSetChr.ReplaceGene(i, new Gene(new List<int> { 0 }));
                    curChr.ReplaceGene(i, new Gene(suffix[i]));
                }
                var preChromosome = new List<IChromosome>() { allSetChr, curChr };
                var population = new SemanPopulation(populationMinValue, populationMaxValue, preChromosome);
                ga = new GeneticAlgorithm(population, fitness, selection, crossover, mutation);
                ga.Termination = new TimeEvolvingTermination(System.TimeSpan.FromHours(24 * 30));
                ga.TaskExecutor = new LinearTaskExecutor();
                var trajectory = lightweight && prefix.All(lane => lane.Count == 0)
                    ? new GuildSwitchTrajectorySearch(switchSession.Seeds[0]) : null;
                double lastBestScore = double.NegativeInfinity;
                int stagnantGenerations = 0;

                ga.GenerationRan += delegate
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    var populationMembers = ga.Population.CurrentGeneration.Chromosomes;
                    var eligible = populationMembers.Cast<SemanUBChromosome>().Where(c => c.totalDamage.HasValue).ToList();
                    double genBest = eligible.Count > 0 ? eligible.Max(c => c.totalDamage.Value) : double.NegativeInfinity;
                    if (genBest > lastBestScore)
                    {
                        lastBestScore = genBest;
                        stagnantGenerations = 0;
                    }
                    else
                    {
                        stagnantGenerations++;
                    }
                    string summary;
                    if (lightweight)
                    {
                        var options = eligible.Select(c => c.SwitchCandidate).Where(c => c != null).ToList();
                        if (trajectory != null)
                        {
                            foreach (var option in options) trajectory.Observe(option);
                            int remaining = Math.Min(8, Math.Max(1, populationMembers.Count / 8));
                            while (remaining > 0)
                            {
                                cancellation.Token.ThrowIfCancellationRequested();
                                var input = trajectory.Next();
                                if (input == null) break;
                                var candidate = switchSession.EvaluateProbe(input, cancellation.Token).GetAwaiter().GetResult();
                                if (candidate != null)
                                {
                                    trajectory.Observe(candidate);
                                    options.Add(candidate);
                                }
                                remaining--;
                            }
                        }
                    var next = options.Where(c => !c.ReplayAttempted && retention.CanRecommend(c.Damage, c.Metrics))
                        .Where(c => lightRecommendation == null || c.Damage > lightRecommendation.DamageSum ||
                            c.Damage == lightRecommendation.DamageSum &&
                            (c.Metrics.OperationRows < lightRecommendation.Metrics.OperationRows ||
                             c.Metrics.OperationRows == lightRecommendation.Metrics.OperationRows &&
                             c.Metrics.TotalPresses < lightRecommendation.Metrics.TotalPresses))
                        .OrderByDescending(c => c.Damage).ThenBy(c => c.Metrics.OperationRows).ThenBy(c => c.Metrics.TotalPresses)
                        .FirstOrDefault();
                    summary = retention.Baseline == null ? $"本代候选开关轴 {options.Count} 个" : "当前保留轴 " + retention.Baseline.Description;
                    if (lightRecommendation != null && lightRecommendation != retention.Baseline)
                        summary += "  当前备选轴 " + lightRecommendation.Description;
                    if (next != null)
                    {
                        next.ReplayAttempted = true;
                        try
                        {
                            var verified = switchSession.VerifyCandidate(next.Windows, next.Runs, cancellation.Token)
                                .GetAwaiter().GetResult();
                            var status = retention.Accept(verified, cancellation.Token).GetAwaiter().GetResult();
                            if (status != null)
                            {
                                verified.SemanticLanes = next.SemanticLanes;
                                lightRecommendation = verified;
                                summary += $"  {status}：{verified.Description}";
                            }
                        }
                        catch (Exception ex) when (!cancellation.IsCancellationRequested)
                        {
                            summary += "  开关轴未写回：" + ex.GetBaseException().Message;
                        }
                    }
                }
                else
                {
                    TrackBestSemantic(eligible, cancellation);
                    var scores = eligible.Select(c => c.totalDamage.Value).ToList();
                    summary = scores.Count == 0 ? "暂无无目押" : $"[{scores.Min():N0}, {scores.Max():N0}] {scores.Average():N0}";
                    if (strict) summary = $"可用 {eligible.Count}/{populationMembers.Count}  {summary}";
                }
                ApplyDiversityAndCatastrophe(populationMembers, stagnantGenerations >= 15);
                if (stagnantGenerations >= 15) stagnantGenerations = 0;
                int generation = ga.GenerationsNumber;
                    UnityMainThreadDispatcher.Instance().Enqueue(() =>
                    {
                        if (this == null || cancellation.IsCancellationRequested)
                            return;
                        var time = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        if (lightweight && lightRecommendation != null) bestDamageText.text = lightRecommendation.Description;
                        var newHistoryEntry = $"{time}/{generation}: {summary}";
                        var historyLines = historyTexts.text.Split('\n').ToList();
                        historyLines.Insert(0, newHistoryEntry);
                        if (historyLines.Count() > 20)
                        {
                            historyLines.RemoveAt(historyLines.Count() - 1);
                        }
                        historyTexts.text = string.Join("\n", historyLines);
                    });
                };
            }

            var algorithm = ga;
            var childServer = remoteSimulator;
            gaThread = new Thread(() =>
            {
                Exception error = null;
                bool aborting = false;
                try
                {
                    if (retention != null)
                    {
                        string status;
                        try
                        {
                            retention.Prepare(cancellation.Token).GetAwaiter().GetResult();
                            lightRecommendation = retention.Baseline;
                            status = "当前保留开关轴 " + lightRecommendation.Description;
                        }
                        catch (Exception ex) when (!cancellation.IsCancellationRequested)
                        {
                            status = "无同条件基准：" + ex.GetBaseException().Message;
                        }
                        var baseline = retention.Baseline;
                        UnityMainThreadDispatcher.Instance().Enqueue(() =>
                        {
                            if (this == null || cancellation.IsCancellationRequested) return;
                            if (baseline != null) bestDamageText.text = baseline.Description;
                            historyTexts.text = status;
                        });
                    }
                    if (offline && childServer != null)
                    {
                        RunServerOptimizationLoop(childServer, switchSession, retention,
                            SemanUBChromosome.useValue.Select(v => new List<int>(v)).ToList(),
                            prefix, suffix, populationMinValue, populationMaxValue,
                            target, tpDemandValue, strict, lightweight, cancellation);
                    }
                    else
                    {
                        algorithm.Start();
                    }
                }
                catch (ThreadAbortException)
                {
                    aborting = true;
                }
                catch (Exception ex)
                {
                    if (!cancellation.IsCancellationRequested)
                    {
                        error = ex;
                    }
                }
                finally
                {
                    var jobId = activeServerJobId;
                    activeServerJobId = null;
                    if (!string.IsNullOrEmpty(jobId))
                        childServer?.StopServerOptimization(jobId);
                    try { childServer?.Dispose(); }
                    catch (Exception ex) { if (error == null) error = ex; }
                    // Never touch Unity APIs from an aborting/reloading worker.
                    if (!aborting && !cancellation.IsCancellationRequested && !OfflineServerManager.IsClosing)
                        UnityMainThreadDispatcher.Instance().Enqueue(() =>
                    {
                        if (this == null || cancellation.IsCancellationRequested || ga != algorithm)
                            return;
                        if (remoteSimulator == childServer)
                            remoteSimulator = null;
                        if (MyGameCtrl.Instance != null)
                            MyGameCtrl.Instance.IsGAUbMode = false;
                        if (error != null)
                        {
                            UnityEngine.Debug.LogException(error);
                            MainManager.Instance.WindowMessage("优化失败：" + error.GetBaseException().Message);
                        }
                    });
                }
            }) { IsBackground = true };
            gaThread.Start();
        }

        private void TrackBestSemantic(List<SemanUBChromosome> eligible, CancellationTokenSource cancellation)
        {
            var candidate = eligible.OrderByDescending(c => c.totalDamage.Value).FirstOrDefault();
            if (candidate == null || bestSemantic != null && candidate.totalDamage.Value <= bestSemantic.Score) return;
            var result = new SemanticBest(candidate);
            bestSemantic = result;
            UnityMainThreadDispatcher.Instance().Enqueue(() =>
            {
                if (this == null || cancellation.IsCancellationRequested || bestSemantic != result) return;
                SaveSeman(result.Lanes, result.Score.ToString("N0"), false);
            });
        }

        private void RunServerOptimizationLoop(
            RemoteSimulator simulator, GuildStrictSwitchSession switchSession, GuildSwitchRetention retention,
            List<List<int>> allowedValues, List<List<int>> fixedPrefix, List<List<int>> initialSuffix,
            int popMin, int popMax, SemanOptimizationTarget target, int tpDemand,
            bool strict, bool lightweight, CancellationTokenSource cancellation)
        {
            var token = cancellation.Token;
            IReadOnlyList<int> seeds = switchSession != null
                ? (IReadOnlyList<int>)switchSession.Seeds
                : (target == SemanOptimizationTarget.ExpectedDamage ? simulator.GetExpectedDamageSeeds() : null);

            int configuredCores = maxCpuCores > 0 ? maxCpuCores : Math.Max(1, Environment.ProcessorCount);
            if (cpuCoreInput != null && int.TryParse(cpuCoreInput.text, out var parsedCores))
                configuredCores = Math.Max(1, Math.Min(configuredCores, parsedCores));
            serverGeneration = 0;
            decimal? baseDmg = retention?.Baseline?.DamageSum;
            int? baseRows = retention?.Baseline?.Metrics?.OperationRows;
            var startResp = simulator.StartServerOptimization(
                allowedValues, fixedPrefix, initialSuffix, popMin, popMax,
                target, tpDemand, strict, lightweight, seeds, configuredCores, baseDmg, baseRows, token).GetAwaiter().GetResult();
            string jobId = startResp.Value<string>("JobId");
            if (string.IsNullOrEmpty(jobId))
                throw new InvalidOperationException("脱机服务端未能启动优化任务。");
            activeServerJobId = jobId;
            lastServerJobId = jobId;

            int lastLoggedGen = -1;
            decimal? syncedBaseDmg = baseDmg;
            int? syncedBaseRows = baseRows;

            while (!token.IsCancellationRequested)
            {
                var status = simulator.PollServerOptimization(jobId, token).GetAwaiter().GetResult();
                int gen = status.Value<int>("Generation");
                serverGeneration = gen;
                double? latestDamage = status["LatestDamage"]?.Type == Newtonsoft.Json.Linq.JTokenType.Null
                    ? (double?)null : status.Value<double?>("LatestDamage");
                string summary = status.Value<string>("Summary") ?? "";
                bool hasSwitchEvent = false;

                if (!lightweight)
                {
                    double? bestScore = status["BestScore"]?.Type == Newtonsoft.Json.Linq.JTokenType.Null
                        ? (double?)null : status.Value<double?>("BestScore");
                    if (bestScore.HasValue && (bestSemantic == null || bestScore.Value > bestSemantic.Score))
                    {
                        var lanes = status["BestLanes"]?.ToObject<List<List<int>>>();
                        if (lanes != null && lanes.Count == 5)
                        {
                            var result = new SemanticBest(bestScore.Value, lanes);
                            bestSemantic = result;
                            UnityMainThreadDispatcher.Instance().Enqueue(() =>
                            {
                                if (this == null || token.IsCancellationRequested || bestSemantic != result) return;
                                SaveSeman(result.Lanes, result.Score.ToString("N0"), false);
                            });
                        }
                    }
                }
                else if (switchSession != null && retention != null)
                {
                    long evalCount = status.Value<long>("EvaluatedCount");
                    long cacheHits = status.Value<long>("CacheHits");
                    if (retention.Baseline != null)
                    {
                        summary = $"已评估 {evalCount}（缓存 {cacheHits}），当前保留轴 {retention.Baseline.Description}";
                        if (lightRecommendation != null && lightRecommendation != retention.Baseline)
                            summary += $"  当前备选轴 {lightRecommendation.Description}";
                    }
                    else if (lightRecommendation != null)
                    {
                        summary = $"已评估 {evalCount}（缓存 {cacheHits}），当前备选轴 {lightRecommendation.Description}";
                    }
                    else
                    {
                        summary = $"已评估 {evalCount}（缓存 {cacheHits}），暂无可用开关轴";
                    }
                    var pendingList = status["PendingSwitchCandidates"] as Newtonsoft.Json.Linq.JArray;
                    if (pendingList != null && pendingList.Count > 0)
                    {
                        var parsedCandidates = new List<(GuildSwitchCandidate Candidate, List<List<int>> SemLanes, bool FromSemantic)>();
                        foreach (var item in pendingList)
                        {
                            var runs = item["Runs"]?.ToObject<BattleSimulationResponse[]>();
                            var semLanes = item["SemanticLanes"]?.ToObject<List<List<int>>>();
                            bool fromSemantic = item.Value<bool>("FromSemantic");
                            if (runs == null || runs.Length != switchSession.Seeds.Length) continue;
                            var windows = GuildStrictSwitchSolver.Evaluate(switchSession.Seeds, runs.Select(r => r.StrictSwitchRun).ToArray());
                            if (windows.Status != GuildStrictSwitchStatus.WindowFeasible || windows.Input == null) continue;
                            parsedCandidates.Add((new GuildSwitchCandidate(windows, runs), semLanes, fromSemantic));
                        }
                        foreach (var entry in parsedCandidates
                            .OrderByDescending(e => e.Candidate.Damage)
                            .ThenBy(e => e.Candidate.Metrics.OperationRows)
                            .ThenBy(e => e.Candidate.Metrics.TotalPresses))
                        {
                            var candidate = entry.Candidate;
                            if (!retention.CanRecommend(candidate.Damage, candidate.Metrics)) continue;
                            if (lightRecommendation != null &&
                                !(candidate.Damage > lightRecommendation.DamageSum ||
                                  (candidate.Damage == lightRecommendation.DamageSum &&
                                   (candidate.Metrics.OperationRows < lightRecommendation.Metrics.OperationRows ||
                                    (candidate.Metrics.OperationRows == lightRecommendation.Metrics.OperationRows &&
                                     candidate.Metrics.TotalPresses < lightRecommendation.Metrics.TotalPresses)))))
                                continue;
                            try
                            {
                                // VerifyCandidate replays the pure switch map against the original runs (semantic or probe) for equivalence.
                                var verified = switchSession.VerifyCandidate(candidate.Windows, candidate.Runs, token).GetAwaiter().GetResult();
                                var acceptStatus = retention.Accept(verified, token).GetAwaiter().GetResult();
                                if (acceptStatus != null)
                                {
                                    verified.SemanticLanes = entry.FromSemantic ? entry.SemLanes : null;
                                    lightRecommendation = verified;
                                    hasSwitchEvent = true;
                                    summary += $"  {acceptStatus}：{verified.Description}";
                                }
                            }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                hasSwitchEvent = true;
                                summary += "  开关轴未写回：" + ex.GetBaseException().Message;
                            }
                        }
                    }
                    var nextBaseDmg = retention.Baseline?.DamageSum;
                    var nextBaseRows = retention.Baseline?.Metrics?.OperationRows;
                    if (nextBaseDmg != syncedBaseDmg || nextBaseRows != syncedBaseRows)
                    {
                        try
                        {
                            simulator.UpdateServerOptimizationBaseline(jobId, nextBaseDmg, nextBaseRows, token).GetAwaiter().GetResult();
                            syncedBaseDmg = nextBaseDmg;
                            syncedBaseRows = nextBaseRows;
                        }
                        catch (Exception) when (!token.IsCancellationRequested)
                        {
                        }
                    }
                }

                bool shouldLog = gen > lastLoggedGen;
                if (shouldLog) lastLoggedGen = gen;
                bool shouldAppendHistory = shouldLog || hasSwitchEvent;
                UnityMainThreadDispatcher.Instance().Enqueue(() =>
                {
                    if (this == null || token.IsCancellationRequested) return;
                    damageText.text = latestDamage?.ToString("N0") ?? "不符合无目押";
                    if (lightweight && lightRecommendation != null) bestDamageText.text = lightRecommendation.Description;
                    if (shouldAppendHistory && !string.IsNullOrEmpty(summary))
                    {
                        var time = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        var newHistoryEntry = $"{time}/{gen}: {summary}";
                        var historyLines = historyTexts.text.Split('\n').ToList();
                        historyLines.Insert(0, newHistoryEntry);
                        if (historyLines.Count > 20) historyLines.RemoveAt(historyLines.Count - 1);
                        historyTexts.text = string.Join("\n", historyLines);
                    }
                });

                bool isRunning = status.Value<bool>("Running");
                if (!isRunning)
                {
                    string serverError = status.Value<string>("Error");
                    if (!string.IsNullOrEmpty(serverError))
                        throw new InvalidOperationException(serverError);
                    break;
                }

                if (gen >= 1 && shouldLog)
                    TryCacheServerPopulation(simulator, jobId, gen, token);

                Thread.Sleep(250);
            }
        }

        private void TryCacheServerPopulation(RemoteSimulator simulator, string jobId, int gen, CancellationToken token)
        {
            try
            {
                var arr = simulator.FetchServerPopulation(jobId, token).GetAwaiter().GetResult();
                CacheServerPopulationArray(arr, gen);
            }
            catch
            {
            }
        }

        private void TryCacheServerPopulationStandalone(string jobId, int gen)
        {
            try
            {
                var arr = RemoteSimulator.TryFetchServerPopulationAsync(jobId, TimeSpan.FromSeconds(1.5)).GetAwaiter().GetResult();
                CacheServerPopulationArray(arr, gen);
            }
            catch
            {
            }
        }

        private void CacheServerPopulationArray(Newtonsoft.Json.Linq.JArray arr, int gen)
        {
            if (arr == null) return;
            var parsed = new List<(List<List<int>> Full, List<List<int>> Suffix, double? Fitness)>(arr.Count);
            foreach (var entry in arr)
            {
                var full = entry["Full"]?.ToObject<List<List<int>>>();
                var suf = entry["Suffix"]?.ToObject<List<List<int>>>();
                double? fit = entry["Fitness"]?.Type == Newtonsoft.Json.Linq.JTokenType.Null
                    ? (double?)null : entry.Value<double?>("Fitness");
                if (full != null && suf != null)
                    parsed.Add((full, suf, fit));
            }
            lock (serverPopLock)
            {
                cachedServerPopulation = parsed;
                cachedServerPopulationGeneration = gen;
            }
        }

        private void SaveSeman(List<List<int>> lanes, string score, bool finished, SemanticUbConversionSnapshot conversion = null)
        {
            if (finished && lanes != null)
            {
                lanes = lanes.Select(lane =>
                {
                    var trimmed = lane != null ? new List<int>(lane) : new List<int>();
                    while (trimmed.Count > 0 && trimmed[trimmed.Count - 1] == -1)
                        trimmed.RemoveAt(trimmed.Count - 1);
                    return trimmed;
                }).ToList();
            }
            bestDamageText.text = score;
            for (int i = 0; i < lanes.Count; i++) bestGenesTexts[i].text = string.Join("\n", lanes[i]);
            if (strictSession != null && !strictSession.IsCurrent()) return;
            var settings = GuildManager.StaticsettingData;
            var group = settings.GetCurrentPlayerGroup();
            if (savedLanes != lanes)
            {
                // Only replace the five player lanes, not the boss lane.
                var updated = lanes.ToList();
                if (group.SemanUBExecTimeData != null) updated.AddRange(group.SemanUBExecTimeData.Skip(lanes.Count));
                group.SemanUBExecTimeData = updated;
                if (conversion != null)
                {
                    group.useSequenceUB = conversion.SemanticSequence != null;
                    group.SemanUBSequenceData = conversion.SemanticSequence?.Select(item => item.Lane).ToList() ?? new List<int>();
                }
                try { GuildManager.SaveSettingData(settings); }
                catch (Exception ex)
                {
                    MainManager.Instance.WindowMessage("语义 UB 未保存到磁盘：" + ex.GetBaseException().Message);
                    return;
                }
                savedLanes = lanes;
            }
            if (!finished) return;

            var launch = MainManager.Instance.GuildBattleData;
            var live = MyGameCtrl.Instance.tempData;
            var launchGroup = launch.SettingData.GetCurrentPlayerGroup();
            live.SemanUBExecTimeList = launch.SemanUBExecTimeList = launchGroup.SemanUBExecTimeData = group.SemanUBExecTimeData;
            if (conversion != null)
            {
                live.useSequenceUB = launch.useSequenceUB = launchGroup.useSequenceUB = group.useSequenceUB;
                launchGroup.SemanUBSequenceData = group.SemanUBSequenceData;
                live.SemanUBSequenceData = launch.SemanUBSequenceData = group.useSequenceUB ? group.SemanUBSequenceData : null;
            }
            if (GuildManager.Instance != null) GuildManager.Instance.RefreshAxisTeam(settings.currentPlayerGroupNum);
            MainManager.Instance.WindowMessage($"已回填队伍 {settings.currentPlayerGroupNum + 1} 的语义 UB：{score}");
        }

        public void StopGA() => finishTask ??= FinishRun();

        private static void ApplyDiversityAndCatastrophe(IList<IChromosome> members, bool catastrophe)
        {
            if (members == null || members.Count < 8) return;
            var seenFingerprints = new HashSet<string>();
            var ordered = members.OfType<SemanUBChromosome>()
                .OrderByDescending(c => c.Fitness ?? double.NegativeInfinity)
                .ToList();
            int eliteKeep = Math.Max(2, ordered.Count / 5);
            var rand = RandomizationProvider.Current;
            for (int i = 0; i < ordered.Count; i++)
            {
                var chr = ordered[i];
                var fp = BuildBehaviorFingerprint(chr);
                bool duplicate = !seenFingerprints.Add(fp);
                if (i < eliteKeep) continue;
                if (!duplicate && !(catastrophe && i >= ordered.Count / 2)) continue;
                // Mutate duplicate or catastrophized candidates; half use low-switch uniform tails.
                bool lowSwitch = catastrophe && (i % 2 == 0);
                for (int lane = 0; lane < 5; lane++)
                {
                    var vals = SemanUBChromosome.useValue[lane];
                    if (vals == null || vals.Count == 0) continue;
                    var gene = new List<int>((List<int>)chr.GetGene(lane).Value);
                    int len = Math.Max(1, chr.UbNums != null && lane < chr.UbNums.Count ? chr.UbNums[lane] : gene.Count);
                    while (gene.Count < len) gene.Add(vals[0]);
                    if (lowSwitch)
                    {
                        int tailVal = vals[rand.GetInt(0, vals.Count)];
                        int pivot = rand.GetInt(0, Math.Max(1, len));
                        for (int k = pivot; k < gene.Count; k++) gene[k] = tailVal;
                    }
                    else
                    {
                        int pos = rand.GetInt(0, gene.Count);
                        gene[pos] = vals[rand.GetInt(0, vals.Count)];
                    }
                    chr.ReplaceGene(lane, new Gene(gene));
                }
                chr.Fitness = -1d;
                chr.totalDamage = null;
                chr.SwitchCandidate = null;
                chr.PendingReevaluation = true;
            }
        }

        private static string BuildBehaviorFingerprint(SemanUBChromosome chr)
        {
            var seq = chr.FullSequence();
            var sb = new System.Text.StringBuilder(48);
            for (int i = 0; i < 5; i++)
            {
                if (i > 0) sb.Append('|');
                int fixedLen = chr.FixedPrefix != null && i < chr.FixedPrefix.Count && chr.FixedPrefix[i] != null
                    ? chr.FixedPrefix[i].Count : 0;
                int suffixCount = chr.UbNums != null && i < chr.UbNums.Count ? Math.Max(0, chr.UbNums[i]) : 0;
                int totalCount = fixedLen + suffixCount;
                sb.Append(totalCount).Append(':');
                var lane = i < seq.Count ? seq[i] : null;
                int len = totalCount + 1;
                for (int j = 0; j < len; j++)
                {
                    if (j > 0) sb.Append(',');
                    sb.Append(lane != null && j < lane.Count ? lane[j] : 0);
                }
            }
            return sb.ToString();
        }

        private async Task FinishRun()
        {
            if (!StopRun()) return;
            if (!lightweightRun)
            {
                var best = bestSemantic;
                if (best != null) SaveSeman(best.Lanes, best.Score.ToString("N0"), true);
                return;
            }

            var selected = lightRecommendation;
            var token = destroyCancellationToken;
            SemanticUbConversionSnapshot conversion = null;
            try
            {
                if (selected == null)
                {
                    MainManager.Instance.WindowMessage("本轮没有可用的开关轴，未改动语义 UB。");
                    return;
                }
                if (selected.SemanticLanes == null)
                {
                    bestDamageText.text = "正在转换最终开关轴…";
                    conversion = await strictSession.ConvertFinal(selected.Input, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                bestDamageText.text = "开关轴未转换";
                MainManager.Instance.WindowMessage("开关轴未转为语义 UB：" + ex.GetBaseException().Message);
                return;
            }
            finally { if (!token.IsCancellationRequested) strictSession.RestoreLocalSource(); }
            SaveSeman(selected.SemanticLanes ?? conversion.SemanticLanes, "开关轴 " + selected.Description, true, conversion);
        }

        private bool StopRun()
        {
            if (runCancellation == null || runCancellation.IsCancellationRequested) return false;
            runCancellation.Cancel();
            var jobId = activeServerJobId;
            activeServerJobId = null;
            if (!string.IsNullOrEmpty(jobId))
                remoteSimulator?.StopServerOptimization(jobId);
            if (ga != null && ga.IsRunning)
                ga.Stop();
            remoteSimulator?.Dispose();
            remoteSimulator = null;
            var worker = gaThread;
            if (worker != null && worker != Thread.CurrentThread && worker.IsAlive)
                worker.Join(2000);
            if (worker != null && !worker.IsAlive && gaThread == worker)
                gaThread = null;
            if (MyGameCtrl.Instance != null)
                MyGameCtrl.Instance.IsGAUbMode = false;
            return true;
        }

        public void CopyPopulation()
        {
            if (lastRunOffline)
            {
                int currentGen = serverGeneration;
                int cachedGen;
                lock (serverPopLock) cachedGen = cachedServerPopulationGeneration;
                if (currentGen >= 1 && !string.IsNullOrEmpty(lastServerJobId)
                    && (!string.IsNullOrEmpty(activeServerJobId) || cachedGen < currentGen))
                    TryCacheServerPopulationStandalone(lastServerJobId, currentGen);
                List<(List<List<int>> Full, List<List<int>> Suffix, double? Fitness)> snap;
                lock (serverPopLock) snap = cachedServerPopulation;
                bool strictOffline = lastRunStrict;
                var offlineRows = snap?
                    .Where(c => !strictOffline || c.Fitness.HasValue)
                    .Select(c =>
                    {
                        var genes = strictOffline ? c.Full : c.Suffix;
                        return string.Join(" ", genes.Select(lane => string.Join(",", lane))) + " " + c.Fitness.GetValueOrDefault();
                    }).ToList();
                if (offlineRows == null || offlineRows.Count == 0)
                {
                    if (strictOffline) MainManager.Instance.WindowMessage("暂无无目押轴可复制");
                    return;
                }
                GUIUtility.systemCopyBuffer = string.Join("\n", offlineRows) + "\n";
                MainManager.Instance.WindowMessage("已复制到剪贴板");
                return;
            }

            bool strict = ga == null ? strictSwitches.isOn : ((SemanUBFitness)ga.Fitness).RequireStrictSwitches;
            var rows = ga?.Population.CurrentGeneration?.Chromosomes.Cast<SemanUBChromosome>()
                .Where(c => c.totalDamage.HasValue)
                .Select(c =>
                {
                    var genes = strict ? c.FullSequence() : c.GetGenes().Select(g => (List<int>)g.Value);
                    return string.Join(" ", genes.Select(lane => string.Join(",", lane))) + " " + c.totalDamage.GetValueOrDefault();
                }).ToList();
            if (rows == null || rows.Count == 0)
            {
                if (strict) MainManager.Instance.WindowMessage("暂无无目押轴可复制");
                return;
            }
            GUIUtility.systemCopyBuffer = string.Join("\n", rows) + "\n";
            MainManager.Instance.WindowMessage("已复制到剪贴板");
        }

        private void OnDestroy()
        {
            StopRun();
        }

        private void OnApplicationQuit()
        {
            StopRun();
        }

    }
}
