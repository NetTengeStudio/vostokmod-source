[assembly: System.Reflection.AssemblyVersion("1.2.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.2.0.0")]
[assembly: System.Reflection.AssemblyMetadata("GameVersion", "1.15.40.0")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("BarotraumaCore")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Concentus.NetStandard")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Farseer.NetStandard")]
#if CLIENT
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("MonoGame.Framework.Windows.NetStandard")]
#elif SERVER
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("DedicatedServer")]
#endif


