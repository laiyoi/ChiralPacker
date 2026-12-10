using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public enum AssetCategory
{
    Entity,
    Component,
    ModelMesh,
    Skeleton,
    Material,
    Texture,
    Animation,
    Audio,
    LightAndFx,
    NodeGraph,
    Config,
    Other
}

public enum TraversalDecision
{
    DeepFollow,
    BoundedProbe,
    LeafOnly,
    StopAndSkip
}

public sealed record CrawledNode(
    string ObjectId,
    int GroupId,
    int ObjectIndex,
    string TypeName,
    string Category,
    string Decision,
    int Depth,
    string RefChain,
    string? DisplayName,
    Dictionary<string, object?>? Summary);

public sealed record CrawledEdge(
    string FromId,
    string ToId,
    string FieldPath,
    string PointerKind,
    bool CrossGroup);

public sealed record CrawlWarning(
    string ObjectId,
    string Reason);

public sealed record CrawlStats(
    int TotalNodes,
    int TotalEdges,
    int CrossGroupEdges,
    int DistinctGroupsTouched,
    int GroupReadPasses,
    double ElapsedSeconds,
    Dictionary<string, int> CountsByCategory,
    Dictionary<string, int> CountsByType);

public sealed record CrawlResult(
    List<string> Roots,
    CrawlStats Stats,
    List<CrawledNode> Nodes,
    List<CrawledEdge> Edges,
    List<CrawlWarning> Warnings);
