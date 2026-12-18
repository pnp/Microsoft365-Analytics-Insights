namespace Common.Entities.Migrations
{
    using System.CodeDom.Compiler;
    using System.Data.Entity.Migrations.Infrastructure;
    using System.Resources;

    [GeneratedCode("EntityFramework.Migrations", "6.5.2")]
    public sealed partial class PinConversationThreadPages : IMigrationMetadata
    {
        private readonly ResourceManager Resources = new ResourceManager(typeof(PinConversationThreadPages));
        string IMigrationMetadata.Id => "202612181430001_PinConversationThreadPages";
        string IMigrationMetadata.Source => null;
        string IMigrationMetadata.Target => Resources.GetString("Target");
    }
}
