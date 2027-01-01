#!/usr/bin/env python3
"""The exact production conveyor searches on made-up conveyor networks (SE-3435).

Usage: python3 tests/accounting-conveyors/run.py NEW_DIRECTORY
No native host. The result has to be the same as with one search per pair of blocks, which froze a server.
"""

from pathlib import Path
import shutil
import subprocess
import sys

repo = Path(__file__).resolve().parents[2]
out = Path(sys.argv[1]).resolve()
out.mkdir(parents=True, exist_ok=False)
for name in ("ConveyorGraph.cs", "RecordingTime.cs"):
    shutil.copy2(repo / "ServerPlugin/Accounting" / name, out / name)
shutil.copy2(Path(__file__).with_name("Program.cs"), out / "Program.cs")
(out / "Conveyors.csproj").write_text(
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>'
    "<ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
)
subprocess.run(
    ["dotnet", "run", "--project", str(out / "Conveyors.csproj"), "-c", "Release"], check=True
)
