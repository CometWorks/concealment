#!/usr/bin/env python3
"""Compares jumping over steady operation with calculating every step, on made-up bases (SE-3421).

Usage: python3 tests/accounting-steady/run.py NEW_DIRECTORY [BASES] [HOURS] [SEED,SEED,...]
No native host.
"""

from pathlib import Path
import shutil
import subprocess
import sys

repo = Path(__file__).resolve().parents[2]
out = Path(sys.argv[1]).resolve()
out.mkdir(parents=True, exist_ok=False)
names = ("OfflineModel.cs", "OfflineModel.Cycles.cs", "OfflineModel.Steady.cs")
for name in ("OfflineProfile.cs", "SunWorkPath.cs", "OfflineModel.Index.cs") + names:
    shutil.copy2(repo / "ServerPlugin/Accounting" / name, out / name)
# The same model without the jumps.
for name in names:
    text = (out / name).read_text().replace("OfflineModel", "StepModel")
    if name == "OfflineModel.cs":
        step = "			steady.Step(ref elapsed, step, choice, productionRate, maximum, sunEnd);\n"
        assert text.replace("\r\n", "\n").count(step) == 1
        text = text.replace("\r\n", "\n").replace(step, "")
    (out / name.replace("Offline", "Step")).write_text(text)
shutil.copy2(Path(__file__).with_name("Program.cs"), out / "Program.cs")
(out / "Steady.csproj").write_text(
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>'
    "<ImplicitUsings>enable</ImplicitUsings><NoWarn>CS0649</NoWarn></PropertyGroup></Project>"
)
subprocess.run(
    ["dotnet", "run", "--project", str(out / "Steady.csproj"), "-c", "Release", "--"]
    + sys.argv[2:],
    check=True,
)
