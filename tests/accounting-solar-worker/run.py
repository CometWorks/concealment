from pathlib import Path
import hashlib, json, subprocess, sys

root = Path(__file__).resolve().parents[2]
source = root / "ServerPlugin/Accounting/AccountingEngine.SolarWorker.cs"
out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=False)
(out / "Check.csproj").write_text(
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><LangVersion>14</LangVersion></PropertyGroup></Project>'
)
(out / "Subject.cs").write_bytes(source.read_bytes())
for name in ["Checks.cs", "Scheduler.cs"]:
    (out / name).write_bytes((Path(__file__).parent / name).read_bytes())
(out / "inputs.json").write_text(
    json.dumps(
        {
            "source": str(source),
            "sha256": hashlib.sha256(source.read_bytes()).hexdigest(),
            "boundary": "Exact dispatch helper, controlled scheduler. Covers dispatch, cancellation and joining. Native physics needs a separate rehearsal.",
        },
        indent=2,
    )
    + "\n"
)
subprocess.run(
    ["dotnet", "run", "--project", str(out / "Check.csproj"), "-c", "Release"],
    check=True,
)
