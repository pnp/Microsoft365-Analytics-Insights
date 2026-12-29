# Debugging Solution in VS 
To avoid storing sensitive credentials and configuration in git, we have exclusions setup for debug versions of configuration files. The debug templates are here for each project type.

The samples use `Identity_` and `Resources_` names. Existing untracked transforms still work: the portal and WebJobs read legacy names for at least two stable releases. To migrate a local copy, move the runtime ID, tenant and secret together, and move the Language endpoint and optional key together. An omitted grouped credential does not inherit the old one. Rename `SPOInsightsEntities` to `Resources_AnalyticsDatabase` without changing its provider or authentication. Do not rename imports or filters. See the [configuration reference](https://github.com/pnp/Microsoft365-Analytics-Insights/wiki/Configuration%20Reference) for all aliases.

To compile these projects in visual studio, you need to copy one of the templates to your project folder

| Project | Required Template
|-|-|
|App.ControlPanel.WinForms | ControlPanel/App.Debug.config |
| Tests.UnitTests | Unit tests/App.Debug.config
|WebJob.AppInsightsImporter & WebJob.Office365ActivityImporter | Webjobs/App.Debug.config
|Web | Web/Web.Debug.config

Each executable project merges its template with the transform for the build configuration before it builds. `App.ControlPanel.WinForms`, `Tests.UnitTests` and both WebJobs do it like this:

```xml
  <Target Name="TransformAppConfig" BeforeTargets="PrepareForBuild">
    <TransformXml Source="App.Template.config" Transform="App.$(Configuration).config" Destination="App.config" />
  </Target>
```

`Web` does the same with `Web.Template.config` and `Web.$(Configuration).config`, in its `BeforeBuild` target. A Debug build fails at this step until the Debug transform has been copied in. See *Before your first build* in [CONTRIBUTING.md](../../CONTRIBUTING.md#before-your-first-build-create-your-local-config-files) for a script that copies them all.
