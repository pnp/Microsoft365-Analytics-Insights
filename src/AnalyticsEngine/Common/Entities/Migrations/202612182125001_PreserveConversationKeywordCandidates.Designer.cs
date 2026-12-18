namespace Common.Entities.Migrations
{
    using System.CodeDom.Compiler;
    using System.Data.Entity.Migrations.Infrastructure;
    using System.Resources;

    [GeneratedCode("EntityFramework.Migrations", "6.5.2")]
    public sealed partial class PreserveConversationKeywordCandidates : IMigrationMetadata
    {
        private readonly ResourceManager Resources = new ResourceManager(typeof(PreserveConversationKeywordCandidates));
        string IMigrationMetadata.Id => "202612182125001_PreserveConversationKeywordCandidates";
        string IMigrationMetadata.Source => null;
        string IMigrationMetadata.Target => Resources.GetString("Target");
    }
}
