#!/usr/bin/env python3
"""Compile real generator output against freshly verified Unity SDK assemblies."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
REPOSITORY = HERE.parent.parent
SAMPLE = REPOSITORY / "samples/HelloWorld"


def fail(message):
    raise SystemExit(message)


def run(arguments, cwd=HERE, **kwargs):
    return subprocess.run([str(arg) for arg in arguments], cwd=cwd, check=True, **kwargs)


def main():
    editor = Path(os.environ.get("UNITY_EDITOR", ""))
    if not editor.is_file():
        fail("Set UNITY_EDITOR to the sample's pinned Unity editor executable.")
    run([REPOSITORY / "scripts/verify-unity-compile.sh"], cwd=REPOSITORY)
    # Unity 7 compiles through MSBuild. Use its actual Editor references and compiler.
    assemblies = list((SAMPLE / "Library/MSBuild/obj").glob("*/Release/NeoCompose.Unity.dll"))
    if not assemblies:
        fail("Unity produced no NeoCompose.Unity.dll under Library/MSBuild/obj.")
    response = max(assemblies, key=lambda path: path.stat().st_mtime_ns).with_name("Unity.ReferencePaths.txt")
    references = {}
    for line in response.read_text(encoding="utf-8-sig").splitlines():
        path = Path(line)
        if not path.is_file():
            fail(f"Unity reference is missing: {path}")
        references[path.name] = path
    runtime = references.get("System.Runtime.dll")
    if not runtime:
        fail(f"Missing System.Runtime.dll in {response}.")
    sdk = next((parent for parent in runtime.parents if parent.name == "DotNetSdk"), None)
    if not sdk:
        fail("Expected Unity 7's .NET SDK in the Editor reference paths.")
    dotnet = sdk / ("dotnet.exe" if os.name == "nt" else "dotnet")
    sdk_config = SAMPLE / "global.json"
    if not sdk_config.is_file():
        fail(f"Unity did not generate {sdk_config}. Import HelloWorld with the pinned editor.")
    version = json.loads(sdk_config.read_text(encoding="utf-8-sig"))["sdk"]["version"]
    compiler = sdk / "sdk" / version / "Roslyn/bincore/csc.dll"
    if not compiler.is_file():
        fail(f"Unity compiler missing: {compiler}")
    runtime = SAMPLE / "Library/ScriptAssemblies/NeoCompose.Unity.dll"
    if not runtime.is_file():
        fail("The freshly compiled NeoCompose.Unity.dll is missing.")
    references[runtime.name] = runtime
    compose = Path(os.environ.get("NEO_COMPOSE_SOURCE", REPOSITORY.parent / "neo-compose"))
    generator = compose / "scripts/extension-codegen-fixtures.ts"
    if not generator.is_file():
        fail("Set NEO_COMPOSE_SOURCE to the neo-compose checkout containing scripts/extension-codegen-fixtures.ts.")
    with tempfile.TemporaryDirectory(prefix="neo-extension-codegen-") as temporary:
        output = Path(temporary)
        run(["node", "--import", "tsx", generator, output], cwd=compose)
        for folder, version in [("9.0", "9.0"), ("14.0", "14.0"), ("unity7", "9.0"), ("unity7", "14.0")]:
            name = f"{folder}-{version}" if folder == "unity7" else version
            sources = sorted((output / folder).rglob("*.cs")) + [HERE / "Consumers9.cs"]
            if version == "14.0":
                sources.append(HERE / "Consumers14.cs")
            arguments = ["-nologo", "-target:library", "-nostdlib+", "-nullable:enable", f"-langversion:{version}", f'-out:"{output / (name + ".dll")}"']
            if folder == "unity7" and version == "14.0":
                arguments.append("-define:NET10_0_OR_GREATER")
            arguments += [f'-r:"{path}"' for path in references.values()]
            arguments += [f'"{source}"' for source in sources]
            rsp = output / f"{name}.rsp"
            rsp.write_text("\n".join(arguments) + "\n")
            run([dotnet, compiler, "@" + str(rsp)], cwd=SAMPLE)
        readonly_consumer = output / "ReadonlySetter.cs"
        readonly_consumer.write_text('using ExtensionFixtures; class ReadonlySetter { void Set(IReadOnlyPerson value) { value.FullName = "Changed"; } }')
        for prefix in ("", "unity7-"):
            for version, consumer, error in [
                ("9.0", HERE / "Consumers14.cs", "CS1061"),
                ("14.0", readonly_consumer, "CS0200"),
            ]:
                response = output / f"{prefix}{version}.rsp"
                negative = output / "negative.rsp"
                negative.write_text(response.read_text() + f'"{consumer}"\n')
                rejected = subprocess.run([dotnet, compiler, "@" + str(negative)], cwd=SAMPLE, capture_output=True, text=True)
                if rejected.returncode == 0:
                    fail(f"{response.name}: {consumer.name} unexpectedly compiled.")
                if f"error {error}" not in rejected.stdout:
                    fail(f"{response.name}: expected {error} for {consumer.name}\n" + rejected.stdout + rejected.stderr)
        reflection = output / "ProjectionMembers.exe"
        reflection_response = output / "reflection.rsp"
        reflection_response.write_text("\n".join([
            "-nologo", "-target:exe", "-nostdlib+", "-langversion:9.0", f'-out:"{reflection}"',
            *[f'-r:"{path}"' for path in references.values()], f'-r:"{output / "9.0.dll"}"', f'"{HERE / "ProjectionMembers.cs"}"',
        ]) + "\n")
        run([dotnet, compiler, "@" + str(reflection_response)], cwd=SAMPLE)
        # Make the reflected Unity and package dependencies available to CoreCLR.
        for path in references.values():
            if path.name.startswith(("Unity", "NeoCompose", "Newtonsoft")):
                shutil.copyfile(path, output / path.name)
        reflection.with_suffix(".runtimeconfig.json").write_text(json.dumps({
            "runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}
        }))
        run([dotnet, reflection, output / "projection-members.json"])
        print("Generated extension wrappers compile against Unity references at C# 9 and C# 14.")


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        sys.exit(error.returncode)
