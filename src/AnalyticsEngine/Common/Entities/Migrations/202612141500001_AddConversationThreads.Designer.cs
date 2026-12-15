namespace Common.Entities.Migrations
{
    using System.CodeDom.Compiler;
    using System.Data.Entity.Migrations.Infrastructure;
    using System.Resources;

    [GeneratedCode("EntityFramework.Migrations", "6.5.2")]
    public sealed partial class AddConversationThreads : IMigrationMetadata
    {
        private readonly ResourceManager Resources = new ResourceManager(typeof(AddConversationThreads));
        string IMigrationMetadata.Id => "202612141500001_AddConversationThreads";
        string IMigrationMetadata.Source => null;
        string IMigrationMetadata.Target => Resources.GetString("Target");
    }
}