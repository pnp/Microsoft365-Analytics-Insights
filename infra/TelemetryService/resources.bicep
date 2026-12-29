targetScope = 'resourceGroup'

param location string
param webAppName string
param namePrefix string
param vnetAddressPrefix string
param appIntegrationSubnetPrefix string
param privateEndpointSubnetPrefix string
param azureAdTenantId string
param azureAdClientId string

@description('Load App Service Authentication\'s first-party modules (WEBSITE_LOAD_FIRST_PARTY_AUTH), which validate tokens with MISE v2. App Service only accepts the setting on a subscription it has enabled for first-party authentication, so set this to false anywhere else.')
param loadFirstPartyAuth bool = true

param enablePlatformDiagnostics bool = false

param historyAlertActionGroupId string = ''

@minValue(0)
@maxValue(2147483647)
param historyDataUsageThresholdGiB int = 0

@allowed([
  'Off'
  'Collect'
  'Alert'
])
param historyPartitionStatisticsMode string = 'Off'

param telemetryRolloutUtc string = ''

@secure()
param telemetrySecret string = ''

param tags object

var suffix = take(uniqueString(subscription().id, resourceGroup().id), 6)
var compactPrefix = toLower(replace(namePrefix, '-', ''))
var appServicePlanName = take('asp-${namePrefix}-${suffix}', 40)
var vnetName = take('vnet-${namePrefix}-${suffix}', 64)
var appIntegrationSubnetName = 'snet-app-integration'
var privateEndpointSubnetName = 'snet-private-endpoints'
var appIntegrationNsgName = take('nsg-${namePrefix}-app-${suffix}', 80)
var cosmosAccountName = take('cosmos${compactPrefix}${suffix}', 44)
var cosmosDatabaseName = 'Telemetry'
var currentContainerName = 'Current'
var historyContainerName = 'History'
// One year, the longest the maintainers keep uploaded history. Cosmos DB counts it from each record's last write.
var historyRetentionSeconds = 365 * 24 * 60 * 60
// Must match CosmosConfig.DefaultAnnotationsContainer in Web.Server/WebAppConfig.cs. The app setting below passes
// it explicitly as well, so the two cannot silently disagree.
var annotationsContainerName = 'annotations'
var keyVaultName = take('kv${compactPrefix}${suffix}', 24)
var telemetrySecretName = 'telemetry-upload-signing-key'
var logAnalyticsName = take('log-${namePrefix}-${suffix}', 63)
var diagnosticSettingName = 'telemetry-platform-audit'
var appInsightsName = take('appi-${namePrefix}-${suffix}', 260)
var cosmosPrivateDnsZoneName = 'privatelink.documents.azure.com'
var keyVaultPrivateDnsZoneName = 'privatelink.vaultcore.azure.net'
var keyVaultSecretsUserRoleDefinitionId = subscriptionResourceId(
  'Microsoft.Authorization/roleDefinitions',
  '4633458b-17de-408a-b874-0445c86b69e6'
)
var cosmosDataContributorRoleId = '00000000-0000-0000-0000-000000000002'
var easyAuthIssuer = '${environment().authentication.loginEndpoint}${azureAdTenantId}/v2.0'

resource appIntegrationNsg 'Microsoft.Network/networkSecurityGroups@2024-05-01' = {
  name: appIntegrationNsgName
  location: location
  tags: tags
  properties: {
    securityRules: []
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [
        vnetAddressPrefix
      ]
    }
  }
}

resource appIntegrationSubnet 'Microsoft.Network/virtualNetworks/subnets@2024-05-01' = {
  parent: vnet
  name: appIntegrationSubnetName
  properties: {
    addressPrefix: appIntegrationSubnetPrefix
    networkSecurityGroup: {
      id: appIntegrationNsg.id
    }
    delegations: [
      {
        name: 'app-service-delegation'
        properties: {
          serviceName: 'Microsoft.Web/serverFarms'
        }
      }
    ]
    privateEndpointNetworkPolicies: 'Enabled'
    privateLinkServiceNetworkPolicies: 'Enabled'
  }
}

resource privateEndpointSubnet 'Microsoft.Network/virtualNetworks/subnets@2024-05-01' = {
  parent: vnet
  name: privateEndpointSubnetName
  properties: {
    addressPrefix: privateEndpointSubnetPrefix
    privateEndpointNetworkPolicies: 'Disabled'
    privateLinkServiceNetworkPolicies: 'Enabled'
  }
}

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logAnalyticsName
  location: location
  tags: tags
  properties: {
    retentionInDays: 30
    sku: {
      name: 'PerGB2018'
    }
    features: {
      enableLogAccessUsingOnlyResourcePermissions: true
    }
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: appInsightsName
  location: location
  kind: 'web'
  tags: tags
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logAnalytics.id
    publicNetworkAccessForIngestion: 'Enabled'
    publicNetworkAccessForQuery: 'Enabled'
  }
}

resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  tags: tags
  properties: {
    tenantId: azureAdTenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
    enablePurgeProtection: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Disabled'
    networkAcls: {
      bypass: 'None'
      defaultAction: 'Deny'
    }
  }
}

resource telemetrySigningSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(telemetryRolloutUtc)) {
  parent: keyVault
  name: telemetrySecretName
  properties: {
    value: telemetrySecret
  }
}

resource cosmosAccount 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: cosmosAccountName
  location: location
  kind: 'GlobalDocumentDB'
  tags: tags
  properties: {
    databaseAccountOfferType: 'Standard'
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    locations: [
      {
        locationName: location
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
    capabilities: [
      {
        name: 'EnableServerless'
      }
    ]
    enableFreeTier: false
    enableAutomaticFailover: false
    enableMultipleWriteLocations: false
    publicNetworkAccess: 'Disabled'
    disableLocalAuth: true
    disableKeyBasedMetadataWriteAccess: true
    minimalTlsVersion: 'Tls12'
    networkAclBypass: 'None'
    networkAclBypassResourceIds: []
    isVirtualNetworkFilterEnabled: false
    virtualNetworkRules: []
    ipRules: []
  }
}

resource cosmosDatabase 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: cosmosAccount
  name: cosmosDatabaseName
  properties: {
    resource: {
      id: cosmosDatabaseName
    }
    options: {}
  }
}

resource currentContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: cosmosDatabase
  name: currentContainerName
  properties: {
    resource: {
      id: currentContainerName
      partitionKey: {
        paths: [
          '/AnonClientId'
        ]
        kind: 'Hash'
        version: 2
      }
      indexingPolicy: {
        indexingMode: 'consistent'
        automatic: true
        includedPaths: [
          {
            path: '/*'
          }
        ]
        excludedPaths: [
          {
            path: '/"_etag"/?'
          }
        ]
      }
    }
    options: {}
  }
}

resource historyContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: cosmosDatabase
  name: historyContainerName
  properties: {
    resource: {
      id: historyContainerName
      defaultTtl: historyRetentionSeconds
      partitionKey: {
        paths: [
          '/AnonClientId'
        ]
        kind: 'Hash'
        version: 2
      }
      indexingPolicy: {
        indexingMode: 'consistent'
        automatic: true
        includedPaths: [
          {
            path: '/*'
          }
        ]
        excludedPaths: [
          {
            path: '/"_etag"/?'
          }
        ]
      }
    }
    options: {}
  }
}

// Maintainer annotations: which anonymous client is which customer (see ClientAnnotation). Provisioned here
// because the web app cannot create it: its Cosmos access is Entra data-plane RBAC, which does not authorise
// creating containers, so before this was declared a fresh deployment had no annotations container at all.
// Partitioned on /id, which is what CosmosClientAnnotationStore reads and writes by.
resource annotationsContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: cosmosDatabase
  name: annotationsContainerName
  properties: {
    resource: {
      id: annotationsContainerName
      partitionKey: {
        paths: [
          '/id'
        ]
        kind: 'Hash'
        version: 2
      }
      indexingPolicy: {
        indexingMode: 'consistent'
        automatic: true
        includedPaths: [
          {
            path: '/*'
          }
        ]
        excludedPaths: [
          {
            path: '/"_etag"/?'
          }
        ]
      }
    }
    options: {}
  }
}

resource cosmosPrivateDnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: cosmosPrivateDnsZoneName
  location: 'global'
  tags: tags
}

resource cosmosPrivateDnsVnetLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: cosmosPrivateDnsZone
  name: 'cosmos-vnet-link'
  location: 'global'
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: vnet.id
    }
  }
}

resource cosmosPrivateEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: 'pep-${cosmosAccountName}'
  location: location
  tags: tags
  properties: {
    subnet: {
      id: privateEndpointSubnet.id
    }
    privateLinkServiceConnections: [
      {
        name: 'cosmos-sql'
        properties: {
          privateLinkServiceId: cosmosAccount.id
          groupIds: [
            'Sql'
          ]
        }
      }
    ]
  }
}

resource cosmosPrivateDnsZoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: cosmosPrivateEndpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'cosmos'
        properties: {
          privateDnsZoneId: cosmosPrivateDnsZone.id
        }
      }
    ]
  }
}

resource keyVaultPrivateDnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: keyVaultPrivateDnsZoneName
  location: 'global'
  tags: tags
}

resource keyVaultPrivateDnsVnetLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: keyVaultPrivateDnsZone
  name: 'key-vault-vnet-link'
  location: 'global'
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: vnet.id
    }
  }
}

resource keyVaultPrivateEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: 'pep-${keyVaultName}'
  location: location
  tags: tags
  properties: {
    subnet: {
      id: privateEndpointSubnet.id
    }
    privateLinkServiceConnections: [
      {
        name: 'key-vault'
        properties: {
          privateLinkServiceId: keyVault.id
          groupIds: [
            'vault'
          ]
        }
      }
    ]
  }
}

resource keyVaultPrivateDnsZoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: keyVaultPrivateEndpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'key-vault'
        properties: {
          privateDnsZoneId: keyVaultPrivateDnsZone.id
        }
      }
    ]
  }
}

// Windows, not Linux. App Service Authentication on Linux validated tokens with MISE v1, which does
// not meet the compliance KPI's MISE v2 requirement, and its first-party MISE v2 modules were not yet
// available for Linux in this service's region. An App Service cannot change operating system in
// place: moving an existing Linux deployment means deleting and re-creating the plan and site
// (deploy.ps1 -ReplaceLinuxWebApp does this).
resource appServicePlan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: appServicePlanName
  location: location
  kind: 'app'
  tags: tags
  sku: {
    name: 'B1'
    tier: 'Basic'
    capacity: 1
  }
  properties: {
    reserved: false
    zoneRedundant: false
  }
}

resource webApp 'Microsoft.Web/sites@2024-04-01' = {
  name: webAppName
  location: location
  kind: 'app'
  tags: tags
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    publicNetworkAccess: 'Enabled'
    clientAffinityEnabled: false
    virtualNetworkSubnetId: appIntegrationSubnet.id
    vnetRouteAllEnabled: true
    siteConfig: {
      netFrameworkVersion: 'v10.0'
      metadata: [
        {
          name: 'CURRENT_STACK'
          value: 'dotnet'
        }
      ]
      use32BitWorkerProcess: false
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      scmMinTlsVersion: '1.2'
      http20Enabled: true
      healthCheckPath: '/health'
      remoteDebuggingEnabled: false
      webSocketsEnabled: false
    }
  }
}

// EasyAuth validates bearer tokens with MISE (WEBSITE_AAD_ENABLE_MISE, plus
// WEBSITE_LOAD_FIRST_PARTY_AUTH for MISE v2 - see webAppSettings), while the
// application remains responsible for enforcing dashboard scopes and roles.
resource easyAuthSettings 'Microsoft.Web/sites/config@2024-04-01' = {
  parent: webApp
  name: 'authsettingsV2'
  properties: {
    platform: {
      enabled: true
      runtimeVersion: '~1'
    }
    globalValidation: {
      requireAuthentication: false
      unauthenticatedClientAction: 'AllowAnonymous'
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: azureAdClientId
          openIdIssuer: easyAuthIssuer
        }
        validation: {
          allowedAudiences: [
            azureAdClientId
            'api://${azureAdClientId}'
          ]
          // MUST be set explicitly. With no defaultAuthorizationPolicy the platform
          // materialises allowed_client_applications as an EMPTY array, and EasyAuth reads
          // an empty allow-list as "permit nothing" - so it authenticates the caller and
          // then rejects it with a bare 403 before the request ever reaches the app.
          // The symptom is baffling: anonymous requests succeed (AllowAnonymous) and a
          // token with a bad signature also succeeds (it fails validation, so it is treated
          // as anonymous), while a perfectly valid token is the only thing that gets a 403.
          // The SPA client is this same registration, so allow it explicitly.
          defaultAuthorizationPolicy: {
            allowedApplications: [
              azureAdClientId
            ]
          }
        }
      }
    }
    login: {
      tokenStore: {
        enabled: false
      }
    }
    httpSettings: {
      requireHttps: true
    }
  }
}

resource ftpPublishingPolicy 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: webApp
  name: 'ftp'
  properties: {
    allow: false
  }
}

resource scmPublishingPolicy 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: webApp
  name: 'scm'
  properties: {
    allow: false
  }
}

resource keyVaultRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(keyVault.id, webApp.id, keyVaultSecretsUserRoleDefinitionId)
  scope: keyVault
  properties: {
    principalId: webApp.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: keyVaultSecretsUserRoleDefinitionId
  }
}

resource cosmosDataRoleAssignment 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-11-15' = {
  parent: cosmosAccount
  name: guid(cosmosAccount.id, webApp.id, cosmosDataContributorRoleId)
  properties: {
    principalId: webApp.identity.principalId
    roleDefinitionId: '${cosmosAccount.id}/sqlRoleDefinitions/${cosmosDataContributorRoleId}'
    scope: cosmosAccount.id
  }
}

resource webAppSettings 'Microsoft.Web/sites/config@2024-04-01' = {
  parent: webApp
  name: 'appsettings'
  properties: union({
    ASPNETCORE_ENVIRONMENT: 'Production'
    WEBSITE_RUN_FROM_PACKAGE: '1'
    WEBSITE_VNET_ROUTE_ALL: '1'
    WEBSITE_HEALTHCHECK_MAXPINGFAILURES: '5'
    SCM_DO_BUILD_DURING_DEPLOYMENT: 'false'
    // On its own this gives MISE v1, which does not satisfy the MISE compliance KPI (it requires
    // v2). v2 additionally needs WEBSITE_LOAD_FIRST_PARTY_AUTH, added below.
    WEBSITE_AAD_ENABLE_MISE: 'true'
    CosmosDb__AccountEndpoint: cosmosAccount.properties.documentEndpoint
    CosmosDb__DatabaseName: cosmosDatabaseName
    CosmosDb__ContainerNameCurrent: currentContainerName
    CosmosDb__ContainerNameHistory: historyContainerName
    CosmosDb__ContainerNameAnnotations: annotationsContainerName
    AzureAd__Instance: environment().authentication.loginEndpoint
    AzureAd__TenantId: azureAdTenantId
    AzureAd__ClientId: azureAdClientId
    AzureAd__Scopes: 'Telemetry.Read'
    AZURE_TENANT_ID: azureAdTenantId
    DashboardCacheSeconds: '60'
    MaxDashboardItems: '5000'
    // Telemetry is emitted in-process by Azure.Monitor.OpenTelemetry.AspNetCore (see
    // Web.Server/Program.cs). Deliberately no ApplicationInsightsAgent_EXTENSION_VERSION:
    // on Windows that codeless agent would attach as well and instrument the app twice.
    APPLICATIONINSIGHTS_CONNECTION_STRING: appInsights.properties.ConnectionString
  }, empty(telemetryRolloutUtc) ? {} : {
    TelemetryRolloutUtc: telemetryRolloutUtc
    TelemetrySecret: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=${telemetrySecretName})'
  }, loadFirstPartyAuth ? {
    // Makes App Service Authentication load its first-party modules, which validate tokens with
    // MISE v2. App Service rejects this setting unless it has enabled the subscription for
    // first-party authentication.
    WEBSITE_LOAD_FIRST_PARTY_AUTH: 'true'
  } : {})
  dependsOn: [
    // The app checks its containers when it starts (CosmosSchemaVerifier), and a settings change restarts it.
    annotationsContainer
    cosmosDataRoleAssignment
    cosmosPrivateDnsZoneGroup
    currentContainer
    historyContainer
    keyVaultPrivateDnsZoneGroup
    keyVaultRoleAssignment
    telemetrySigningSecret
  ]
}

resource keyVaultDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (enablePlatformDiagnostics) {
  name: diagnosticSettingName
  scope: keyVault
  properties: {
    workspaceId: logAnalytics.id
    logs: [
      {
        category: 'AuditEvent'
        enabled: true
      }
    ]
  }
}

resource cosmosDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (enablePlatformDiagnostics) {
  name: diagnosticSettingName
  scope: cosmosAccount
  properties: {
    workspaceId: logAnalytics.id
    logs: [
      {
        category: 'ControlPlaneRequests'
        enabled: true
      }
    ]
  }
}

resource historyDataUsageAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = if (historyDataUsageThresholdGiB > 0) {
  name: 'telemetry-history-data-usage'
  location: 'global'
  tags: tags
  properties: {
    description: 'History container data usage exceeded the configured storage budget.'
    enabled: true
    autoMitigate: true
    severity: 3
    scopes: [
      cosmosAccount.id
    ]
    evaluationFrequency: 'PT15M'
    windowSize: 'PT30M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'HistoryDataUsage'
          criterionType: 'StaticThresholdCriterion'
          metricNamespace: 'Microsoft.DocumentDB/databaseAccounts'
          metricName: 'DataUsageV2'
          skipMetricValidation: false
          dimensions: [
            {
              name: 'DatabaseName'
              operator: 'Include'
              values: [
                cosmosDatabaseName
              ]
            }
            {
              name: 'CollectionName'
              operator: 'Include'
              values: [
                historyContainerName
              ]
            }
          ]
          operator: 'GreaterThan'
          threshold: historyDataUsageThresholdGiB * 1073741824 // GiB to bytes.
          timeAggregation: 'Maximum'
        }
      ]
    }
    actions: [
      {
        actionGroupId: historyAlertActionGroupId
      }
    ]
  }
  dependsOn: [
    historyContainer
  ]
}

resource historyPartitionDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (historyPartitionStatisticsMode != 'Off') {
  name: 'telemetry-history-partition-statistics'
  scope: cosmosAccount
  properties: {
    workspaceId: logAnalytics.id
    logAnalyticsDestinationType: 'Dedicated'
    logs: [
      {
        category: 'PartitionKeyStatistics'
        enabled: true
      }
    ]
  }
}

resource historyPartitionSizeAlert 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = if (historyPartitionStatisticsMode == 'Alert') {
  name: 'telemetry-history-largest-reported-partition'
  location: location
  kind: 'LogAlert'
  tags: tags
  properties: {
    description: 'A reported logical partition in History exceeded 70% of the default 20 GiB limit. This alert does not identify the partition.'
    enabled: true
    autoMitigate: true
    severity: 2
    scopes: [
      logAnalytics.id
    ]
    evaluationFrequency: 'PT1H'
    windowSize: 'PT1H'
    skipQueryValidation: false
    criteria: {
      allOf: [
        {
          query: join([
            'CDBPartitionKeyStatistics'
            '| where _ResourceId =~ "${cosmosAccount.id}"'
            '| where DatabaseName == "${cosmosDatabaseName}" and CollectionName == "${historyContainerName}"'
            '| summarize arg_max(SizeKb, TimeGenerated)'
            '| where isnotnull(SizeKb)'
            '| project TimeGenerated, SizeKb'
          ], '\n')
          metricMeasureColumn: 'SizeKb'
          timeAggregation: 'Maximum'
          operator: 'GreaterThan'
          // Microsoft Learn's example warns at 70% of 20 GiB, in the table's KiB units.
          threshold: 14 * 1024 * 1024
        }
      ]
    }
    actions: {
      actionGroups: [
        historyAlertActionGroupId
      ]
    }
  }
  dependsOn: [
    historyPartitionDiagnostics
  ]
}

resource webAppDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (enablePlatformDiagnostics) {
  name: diagnosticSettingName
  scope: webApp
  properties: {
    workspaceId: logAnalytics.id
    logs: [
      {
        category: 'AppServiceAuditLogs'
        enabled: true
      }
    ]
  }
}

output webAppName string = webApp.name
output webAppUrl string = 'https://${webApp.properties.defaultHostName}'
output statsApiUrl string = 'https://${webApp.properties.defaultHostName}/api/Telemetry'
output authConfigUrl string = 'https://${webApp.properties.defaultHostName}/api/auth/config'
output easyAuthIssuer string = easyAuthIssuer
output cosmosAccountName string = cosmosAccount.name
output keyVaultName string = keyVault.name
output appServicePrincipalId string = webApp.identity.principalId
