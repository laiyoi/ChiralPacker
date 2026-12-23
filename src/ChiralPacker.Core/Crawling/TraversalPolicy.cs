namespace ChiralPacker.Core.Crawling;

public sealed class CrawlOptions
{
    public int MaxDepth { get; init; } = 16;
    public int MaxProbeDepth { get; init; } = 3;
    public int MaxChildEntityDepth { get; init; } = 2;
    public int MaxNodes { get; init; } = 25000;
    public bool IncludeEdgesInReport { get; init; } = false;
}

/// <summary>
/// Type-routed traversal boundary that prevents Decima graph explosion while preserving
/// full visual, skeletal, animation, and audio closures across streaming groups.
/// </summary>
public static class TraversalPolicy
{
    private static readonly string[] StopTypeSubstrings =
    [
        "PhysicsRagdoll",
        "PhysicsShape",
        "PhysicsMaterial",
        "PhysicsCollision",
        "CollisionShape",
        "Destructible",
        "LocalizedTextResource",
        "NavMesh",
        "AISettings",
        "AIBehavior",
        "Faction",
        "WeatherSetup",
        "WorldSettings",
        "StreamingGraph",
        "ScriptResource",
        "BehaviorTree",
        "Dialogue",
        "Subtitle",
        "Trophy",
        "Telemetry",
        "Spawnpoint",
        "SpawnSetup"
    ];

    public static AssetCategory Categorize(string typeName)
    {
        if (typeName.Equals("EntityResource", StringComparison.Ordinal) ||
            typeName.EndsWith("EntityResource", StringComparison.Ordinal) ||
            typeName.Contains("Prefab", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Entity;

        if (typeName.Equals("Texture", StringComparison.Ordinal) ||
            typeName.Equals("TextureList", StringComparison.Ordinal) ||
            typeName.Equals("UITexture", StringComparison.Ordinal) ||
            typeName.Equals("UITextureFrames", StringComparison.Ordinal))
            return AssetCategory.Texture;

        if (typeName.Contains("KJPRTMat", StringComparison.OrdinalIgnoreCase) ||
            typeName.Equals("ShadingGroup", StringComparison.Ordinal) ||
            typeName.Equals("TextureSet", StringComparison.Ordinal) ||
            typeName.Contains("RenderEffect", StringComparison.OrdinalIgnoreCase) ||
            typeName.Equals("ShaderResource", StringComparison.Ordinal) ||
            typeName.Contains("MaterialResource", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Material;

        if (typeName.Contains("Mesh", StringComparison.OrdinalIgnoreCase) ||
            typeName.Equals("PrimitiveResource", StringComparison.Ordinal) ||
            typeName.Equals("VertexArrayResource", StringComparison.Ordinal) ||
            typeName.Equals("IndexArrayResource", StringComparison.Ordinal) ||
            typeName.Equals("DataBufferResource", StringComparison.Ordinal) ||
            typeName.Contains("SkinnedModel", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("StaticModel", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("ModelPart", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.ModelMesh;

        if (typeName.Equals("Skeleton", StringComparison.Ordinal) ||
            typeName.Equals("SkeletonResource", StringComparison.Ordinal) ||
            typeName.Contains("SkeletonHelper", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("SkeletonMapping", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Skeleton;

        if (typeName.Contains("Animation", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("MorphemeEventMappings", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Animation;

        if (typeName.Equals("GraphSoundResource", StringComparison.Ordinal) ||
            typeName.Equals("GraphProgramResource", StringComparison.Ordinal) ||
            typeName.Equals("NodeConstantsResource", StringComparison.Ordinal) ||
            typeName.Equals("WwiseID", StringComparison.Ordinal) ||
            typeName.Equals("WwiseBankResource", StringComparison.Ordinal) ||
            typeName.Equals("WwiseWemResource", StringComparison.Ordinal) ||
            typeName.Contains("SoundResource", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Audio;

        if (typeName.Contains("Light", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("Particle", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("LensFlare", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("Vfx", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("EffectComponent", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("ArtPartsEffect", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("WaterEffect", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("ImpactEffect", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("OdradekEffect", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("Curve", StringComparison.OrdinalIgnoreCase) ||
            typeName.Equals("Gradient", StringComparison.Ordinal) ||
            typeName.EndsWith("Gradient", StringComparison.Ordinal))
            return AssetCategory.LightAndFx;

        if (typeName.Contains("NodeGraph", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("StateGraph", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.NodeGraph;

        if (typeName.Contains("ComponentResource", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Component;

        if (typeName.Contains("Config", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("Settings", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
            return AssetCategory.Config;

        return AssetCategory.Other;
    }

    public static TraversalDecision Decide(string typeName, AssetCategory category, bool isRoot, int childEntityDepth, CrawlOptions options)
    {
        if (isRoot)
            return TraversalDecision.DeepFollow;

        foreach (var stop in StopTypeSubstrings)
        {
            if (typeName.Contains(stop, StringComparison.OrdinalIgnoreCase))
                return TraversalDecision.StopAndSkip;
        }

        // Leaf binary/media/fact-primitive resources: record & inspect metadata, do not crawl outward.
        if (typeName is "Texture" or "TextureList" or "UITexture" or "UITextureFrames"
            or "VertexArrayResource" or "IndexArrayResource" or "DataBufferResource"
            or "ShaderResource" or "WwiseID" or "WwiseBankResource" or "WwiseWemResource"
            or "Skeleton" or "SkeletonResource"
            or "BooleanFact" or "FloatFact" or "IntFact" or "StringFact" or "EnumFactEntry")
        {
            return TraversalDecision.LeafOnly;
        }

        // Fact declaration/value chains (InitialFactsComponentResource -> *FactValue -> EnumFact -> EnumFactDefinition -> EnumFactEntry):
        // strictly downward data definitions with no outward scene/entity links.
        if (typeName is "InitialFactsComponentResource" or "EnumFact" or "EnumFactDefinition"
            || typeName.EndsWith("FactValue", StringComparison.Ordinal))
        {
            return TraversalDecision.DeepFollow;
        }

        return category switch
        {
            AssetCategory.ModelMesh => TraversalDecision.DeepFollow,
            AssetCategory.Skeleton => TraversalDecision.DeepFollow,
            AssetCategory.Material => TraversalDecision.DeepFollow,
            AssetCategory.Animation => TraversalDecision.DeepFollow,
            AssetCategory.Audio => TraversalDecision.DeepFollow,
            AssetCategory.Entity => childEntityDepth <= options.MaxChildEntityDepth
                ? TraversalDecision.DeepFollow
                : TraversalDecision.StopAndSkip,
            AssetCategory.Component => TraversalDecision.BoundedProbe,
            AssetCategory.LightAndFx => TraversalDecision.DeepFollow,
            AssetCategory.NodeGraph => TraversalDecision.BoundedProbe,
            AssetCategory.Config => TraversalDecision.BoundedProbe,
            _ => TraversalDecision.BoundedProbe
        };
    }

    public static bool IsIgnoredField(string fieldName)
    {
        return fieldName is "PhysicsMaterial" or "Ragdoll" or "CollisionShape"
            or "Faction" or "Localization" or "LocalizedName";
    }
}
