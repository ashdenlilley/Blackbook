using System;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace LenovoLegionToolkit.Lib.Settings;

/// <summary>
/// Settings files are user-writable while the app runs elevated, so a type named in one is only
/// used if it implements one of <paramref name="allowedBaseTypes"/>.
/// </summary>
public class SettingsTypeBinder(params Type[] allowedBaseTypes) : DefaultSerializationBinder
{
    public override Type BindToType(string? assemblyName, string typeName)
    {
        // Assembly.GetType loads the assemblies of generic arguments, and no type we write here is generic.
        if (allowedBaseTypes.Length > 0 && !string.IsNullOrEmpty(assemblyName) && !typeName.Contains('['))
        {
            // Only look in loaded assemblies, so a file can't cause one to be loaded. This includes extensions.
            var name = new AssemblyName(assemblyName).Name;
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name == name)
                .Select(a => a.GetType(typeName))
                .FirstOrDefault(t => t is not null && allowedBaseTypes.Any(b => b.IsAssignableFrom(t)));

            if (type is not null)
                return type;
        }

        throw new JsonSerializationException($"Type '{typeName}, {assemblyName}' is not allowed in settings.");
    }
}
