namespace Citus.Platform.Core.Modules;

/// <summary>DI marker: a module ships its declarative manifest through this interface.</summary>
public interface IModuleManifest
{
    ModuleManifestV1 Manifest { get; }
}
