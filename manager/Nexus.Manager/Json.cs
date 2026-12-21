using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Manager;

/// <summary>JSON settings of the pipe protocols and the config file: camelCase, nulls omitted, unknown fields ignored.</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
