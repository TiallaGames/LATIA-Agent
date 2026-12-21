namespace LLATIA.Agent.ArtifactGraph;

public interface IArtifactGraphStore
{
    ArtifactGraphSnapshot? Save(ArtifactGraphDocument document);

    ArtifactGraphSnapshot? Get(string graphId);

    IReadOnlyList<ArtifactGraphSnapshot> Recent(int maximum = 30);

    ArtifactGraphSnapshot? AddAnnotation(string graphId, ArtifactAnnotation annotation);
}
