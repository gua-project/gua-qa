using System.Text.Json.Serialization;

namespace Gua.Reporting;

public sealed record UiFailureLocation(string File, int Line)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RepositoryRelativePath { get; init; }
}
public sealed record UiCaseFailure(string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UiFailureLocation? Location);
public sealed record UiItemResult(string Name, int Passed, int Failed, int Skipped);
public sealed record UiCaseSummary(int Passed, int Failed, int Skipped, IReadOnlyList<UiCaseFailure> Failures, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<UiItemResult>? Items = null);
