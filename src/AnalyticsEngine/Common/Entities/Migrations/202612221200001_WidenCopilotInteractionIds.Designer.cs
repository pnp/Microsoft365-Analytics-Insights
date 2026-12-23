namespace Common.Entities.Migrations
{
    using System.CodeDom.Compiler;
    using System.Data.Entity.Migrations.Infrastructure;
    using System.Resources;

    [GeneratedCode("EntityFramework.Migrations", "6.5.2")]
    public sealed partial class WidenCopilotInteractionIds : IMigrationMetadata
    {
        private readonly ResourceManager Resources = new ResourceManager(typeof(WidenCopilotInteractionIds));
        string IMigrationMetadata.Id => "202612221200001_WidenCopilotInteractionIds";
        string IMigrationMetadata.Source => null;
        string IMigrationMetadata.Target => Resources.GetString("Target");
    }
}
