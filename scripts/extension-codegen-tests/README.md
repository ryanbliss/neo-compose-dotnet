# Extension codegen compiler tests

Run from the SDK checkout with the Unity 7000.0.0b1 editor used by HelloWorld.

```sh
UNITY_EDITOR=/Applications/Unity/Hub/Editor/7000.0.0b1/Unity.app/Contents/MacOS/Unity \
NEO_COMPOSE_SOURCE=/path/to/neo-compose \
python3 scripts/extension-codegen-tests/run.py
```

The sibling `neo-compose` checkout is used when `NEO_COMPOSE_SOURCE` is omitted.
Install its dependencies first. Unity supplies the .NET SDK.

The harness verifies HelloWorld, reads the Editor's MSBuild reference list,
and compiles fresh fixtures for explicit C# 9 and C# 14 targets. It compiles
the same Unity 7 output twice, with C# 9 and with C# 14 plus
`NET10_0_OR_GREATER`. Both compilations use the Editor's .NET 10 references.
The C# 9 pass checks syntax and wrapper availability only. It does not emulate
a legacy player’s class libraries.

Negative consumers check that modern APIs are absent on the C# 9 path and
that read-only receivers cannot use a setter. A reflection check compares
the projected CLR, Unity, and SDK types with the Unity 7 conflict table.
Compiler outputs stay in a temporary directory.
