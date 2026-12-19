"""Run controlled .NET optimizer regressions with the original predictor for comparison."""
from pathlib import Path
import subprocess

root = Path(__file__).resolve().parents[2]
project = Path(__file__).resolve().parent
baseline = "b827be5c5f9d8ed4f331f86515841ed3a1657109"
old = subprocess.check_output(
    ["git", "show", f"{baseline}:PCRCalculatorServer/OptimizationEngine.cs"],
    cwd=root, encoding="utf-8")
model = old[old.index("    internal sealed class ServerSurrogateModel"):]
legacy = project / "obj" / "LegacySurrogate.cs"
legacy.parent.mkdir(exist_ok=True)
legacy.write_text("using System;\nusing System.Collections.Generic;\n"
                  "namespace PCRCalculatorServer\n{\n" +
                  model.replace("ServerSurrogateModel", "LegacySurrogate"), encoding="utf-8")
try:
    subprocess.run(["dotnet", "run", "--configuration", "Release",
                    "--project", str(project)], cwd=root, check=True)
finally:
    legacy.unlink(missing_ok=True)
