namespace Cordis.Net.Loader;

public sealed class PluginCatalog(Func<string, IPlugin?>? dynamicResolver = null)
{
    private readonly Dictionary<string, Func<IPlugin>> _builtins = new(StringComparer.Ordinal);

    public PluginCatalog Register(string specifier, Func<IPlugin> factory)
    {
        _builtins[specifier] = factory;
        return this;
    }

    public PluginCatalog Register<TPlugin>(string specifier) where TPlugin : IPlugin, new() =>
        Register(specifier, static () => new TPlugin());

    public IPlugin Resolve(string specifier)
    {
        if (_builtins.TryGetValue(specifier, out var factory))
            return factory();

        var dynamicPlugin = dynamicResolver?.Invoke(specifier);
        if (dynamicPlugin is not null)
            return dynamicPlugin;

        throw new KeyNotFoundException($"Plugin specifier '{specifier}' is not registered in PluginCatalog.");
    }
}
