targetScope = 'subscription'

@description('Name of the new resource group.')
@minLength(1)
@maxLength(90)
param resourceGroupName string

@description('Azure region for all regional resources.')
param location string

@description('Existing release-compatible App Service name. Supply this out-of-band.')
@minLength(2)
@maxLength(60)
param webAppName string

@description('Short product prefix used for generated Azure resource names.')
@minLength(3)
@maxLength(18)
param namePrefix string

@description('Address prefix for the dedicated virtual network.')
param vnetAddressPrefix string

@description('Address prefix for the delegated App Service integration subnet.')
param appIntegrationSubnetPrefix string

@description('Address prefix for the private endpoint subnet.')
param privateEndpointSubnetPrefix string

@description('Application (client) ID of the single-tenant Entra SPA/API registration.')
param azureAdClientId string

@description('Load App Service Authentication\'s first-party modules (WEBSITE_LOAD_FIRST_PARTY_AUTH), which validate tokens with MISE v2. App Service only accepts the setting on a subscription it has enabled for first-party authentication, so set this to false anywhere else.')
param loadFirstPartyAuth bool = true

@description('Send selected Key Vault, Cosmos DB and App Service audit logs to the telemetry workspace.')
param enablePlatformDiagnostics bool = false

@description('Resource ID of an existing, approved Azure Monitor action group. Required when creating either History alert.')
param historyAlertActionGroupId string = ''

@description('History container data usage budget in GiB. Zero does not create the metric alert.')
@minValue(0)
@maxValue(2147483647)
param historyDataUsageThresholdGiB int = 0

@description('Off: no partition statistics. Collect: send statistics to the telemetry workspace. Alert: also create the log alert once the table is queryable.')
@allowed([
  'Off'
  'Collect'
  'Alert'
])
param historyPartitionStatisticsMode string = 'Off'

@description('Original UTC rollout instant (yyyy-MM-ddTHH:mm:ssZ). Empty disables legacy uploads.')
param telemetryRolloutUtc string = ''

@description('Legacy verifier only. Required during the 90-day transition; stored in Key Vault.')
@secure()
param telemetrySecret string = ''

@description('Optional additional resource tags.')
param tags object = {}

var defaultTags = {
  Workload: 'Microsoft365AnalyticsTelemetry'
  ManagedBy: 'Bicep'
}

resource resourceGroup 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: union(defaultTags, tags)
}

module telemetryResources './resources.bicep' = {
  name: 'telemetry-resources'
  scope: resourceGroup
  params: {
    location: location
    webAppName: webAppName
    namePrefix: namePrefix
    vnetAddressPrefix: vnetAddressPrefix
    appIntegrationSubnetPrefix: appIntegrationSubnetPrefix
    privateEndpointSubnetPrefix: privateEndpointSubnetPrefix
    azureAdTenantId: tenant().tenantId
    azureAdClientId: azureAdClientId
    loadFirstPartyAuth: loadFirstPartyAuth
    enablePlatformDiagnostics: enablePlatformDiagnostics
    historyAlertActionGroupId: historyAlertActionGroupId
    historyDataUsageThresholdGiB: historyDataUsageThresholdGiB
    historyPartitionStatisticsMode: historyPartitionStatisticsMode
    telemetryRolloutUtc: telemetryRolloutUtc
    telemetrySecret: telemetrySecret
    tags: union(defaultTags, tags)
  }
}

output resourceGroupName string = resourceGroup.name
output webAppName string = telemetryResources.outputs.webAppName
output webAppUrl string = telemetryResources.outputs.webAppUrl
output statsApiUrl string = telemetryResources.outputs.statsApiUrl
output authConfigUrl string = telemetryResources.outputs.authConfigUrl
output easyAuthIssuer string = telemetryResources.outputs.easyAuthIssuer
output cosmosAccountName string = telemetryResources.outputs.cosmosAccountName
output keyVaultName string = telemetryResources.outputs.keyVaultName
output appServicePrincipalId string = telemetryResources.outputs.appServicePrincipalId
