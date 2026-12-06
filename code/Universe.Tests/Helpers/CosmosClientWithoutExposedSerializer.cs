using Microsoft.Azure.Cosmos;

namespace Universe.Tests.Helpers;

internal sealed class CosmosClientWithoutExposedSerializer(Container container) : CosmosClient
{
    public override CosmosClientOptions ClientOptions { get; } = new() { AllowBulkExecution = true };

    public override Container GetContainer(string databaseId, string containerId) => container;

    protected override void Dispose(bool disposing) { }
}
