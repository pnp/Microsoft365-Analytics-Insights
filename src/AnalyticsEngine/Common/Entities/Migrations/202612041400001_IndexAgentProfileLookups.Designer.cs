namespace Common.Entities.Migrations
{
    using System.CodeDom.Compiler;
    using System.Data.Entity.Migrations.Infrastructure;
    using System.Resources;

    [GeneratedCode("EntityFramework.Migrations", "6.5.2")]
    public sealed partial class IndexAgentProfileLookups : IMigrationMetadata
    {
        private readonly ResourceManager Resources = new ResourceManager(typeof(IndexAgentProfileLookups));
        string IMigrationMetadata.Id => "202612041400001_IndexAgentProfileLookups";
        string IMigrationMetadata.Source => null;
        string IMigrationMetadata.Target => Resources.GetString("Target");
    }
}
