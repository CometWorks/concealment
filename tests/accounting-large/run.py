#!/usr/bin/env python3
"""The exact production model on a made-up base of the size that kept a real one out of the world (SE-3421).

Usage: python3 tests/accounting-large/run.py NEW_DIRECTORY [bench HOURS SECONDS [full] [sun]]
No native host. `bench` prints the steps, their cost and the time credited within SECONDS.
`full` starts with full batteries, `sun` adds solar panels.
"""

from pathlib import Path
import shutil
import subprocess
import sys

repo = Path(__file__).resolve().parents[2]
out = Path(sys.argv[1]).resolve()
out.mkdir(parents=True, exist_ok=False)
for name in (
    "OfflineProfile.cs",
    "SunWorkPath.cs",
    "OfflineModel.cs",
    "OfflineModel.Cycles.cs",
    "OfflineModel.Index.cs",
    "OfflineModel.Steady.cs",
):
    shutil.copy2(repo / "ServerPlugin/Accounting" / name, out / name)
# The same model with the rechecks, to compare the results with.
for name in ("OfflineModel.cs", "OfflineModel.Cycles.cs", "OfflineModel.Steady.cs"):
    text = (out / name).read_text().replace("OfflineModel", "PollingModel")
    if name == "OfflineModel.cs":
        assert text.count("if (starved) continue;") == 1
        text = text.replace("if (starved) continue;", "")
        text = text.replace("{ starved = true; break; }", "{ }")
        fills = "if (filled > 0) step = Math.Min(step, filled);"
        assert text.count(fills) == 1
        text = text.replace(
            fills,
            "if (filled > 0) step = Math.Min(step, Math.Min(filled, production.TickFrames));",
        )
    (out / name.replace("Offline", "Polling")).write_text(text)
shutil.copy2(Path(__file__).with_name("Program.cs"), out / "Program.cs")
(out / "Large.csproj").write_text(
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>'
    "<ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
)
subprocess.run(
    ["dotnet", "run", "--project", str(out / "Large.csproj"), "-c", "Release", "--"] + sys.argv[2:],
    check=True,
)
