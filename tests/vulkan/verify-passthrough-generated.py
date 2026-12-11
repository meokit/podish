#!/usr/bin/env python3
"""Compile and exercise the generated host code without the emulator or driver."""
import argparse
from pathlib import Path
import subprocess
import sys
import tempfile
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "graphics/bridge"))
from vulkan_codegen import generate_host


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--dotnet", default="dotnet")
    args = p.parse_args()
    (ROOT / ".tmp").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT / ".tmp") as tmp:
        directory = Path(tmp)
        (directory / "PassthroughVulkanGenerated.g.cs").write_text(generate_host())
        source = escape(str(ROOT / "tests/vulkan/passthrough-generated-smoke.cs"))
        project = directory / "Smoke.csproj"
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net12.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="{source}" />
  </ItemGroup>
</Project>
""")
        subprocess.run([args.dotnet, "run", "--project", str(project), "-c", "Release"], check=True)


if __name__ == "__main__":
    main()
