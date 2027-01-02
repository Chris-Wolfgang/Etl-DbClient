type: fix

The code the `[DbTable]` source generator emits now compiles in projects on C# 7.3, the default for .NET Framework and .NET Standard 2.0. It used a file-scoped namespace and `#nullable enable`, which those projects reject.
