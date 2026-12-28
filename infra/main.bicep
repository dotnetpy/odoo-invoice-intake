// Odoo Invoice Intake in Azure: a new resource group with the site, the API and its storage, plus one
// container and role assignments in the shared resource group (Cosmos DB and Document
// Intelligence are reused; their capacity and keys are not touched).
//
//   az deployment sub what-if  -l <region> -f infra/main.bicep -p infra/main.local.bicepparam
//   az deployment sub create   -l <region> -f infra/main.bicep -p infra/main.local.bicepparam
//
// Always run what-if first and get approval before create.
targetScope = 'subscription'

@description('Region of the application resources.')
param location string

@description('Static Web Apps is offered in a few regions only, and West Europe takes no new sites. The site holds static files only.')
param staticSiteLocation string = 'eastus2'

param resourceGroupName string = 'rg-invoice-intake'

@minLength(3)
@maxLength(11)
param prefix string = 'invintake'

@description('Resource group of the shared Cosmos DB account and Document Intelligence resource.')
param sharedResourceGroup string
param cosmosAccountName string
param cosmosDatabaseName string
param cosmosContainerName string = 'invoice-intake'
param docintelName string

@description('External ID authority, https://<subdomain>.ciamlogin.com/<tenant id>/v2.0')
param authAuthority string

@description('Application (client) id of the API app registration.')
param authAudience string

@allowed(['DryRun', 'Live'])
param odooMode string = 'DryRun'

@description('Days to keep uploaded originals. Each posted bill keeps its own copy in Odoo.')
@minValue(30)
param originalsRetentionDays int = 365

@description('Log Analytics daily ingestion cap in GB (5 GB a month are free).')
param logDailyCapGb string = '0.1'

@allowed([512, 2048, 4096])
param instanceMemoryMB int = 512

@minValue(1)
param maximumInstanceCount int = 4

param budgetAmount int = 1
param budgetEmails array = []
param budgetStartDate string = utcNow('yyyy-MM-01')

@description('Settings that are not in this template: Odoo, Gemini, Groq, quotas. Never committed.')
@secure()
param externalSettings object = {}

resource group 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: {
    app: 'odoo-invoice-intake'
  }
}

module app 'modules/app.bicep' = {
  name: 'invoice-intake-app'
  scope: group
  params: {
    location: location
    staticSiteLocation: staticSiteLocation
    prefix: prefix
    sharedResourceGroup: sharedResourceGroup
    cosmosAccountName: cosmosAccountName
    cosmosDatabaseName: cosmosDatabaseName
    cosmosContainerName: cosmosContainerName
    docintelName: docintelName
    authAuthority: authAuthority
    authAudience: authAudience
    odooMode: odooMode
    originalsRetentionDays: originalsRetentionDays
    logDailyCapGb: logDailyCapGb
    instanceMemoryMB: instanceMemoryMB
    maximumInstanceCount: maximumInstanceCount
    budgetAmount: budgetAmount
    budgetEmails: budgetEmails
    budgetStartDate: budgetStartDate
    externalSettings: externalSettings
  }
}

module shared 'modules/shared-access.bicep' = {
  name: 'invoice-intake-shared-access'
  scope: resourceGroup(sharedResourceGroup)
  params: {
    cosmosAccountName: cosmosAccountName
    cosmosDatabaseName: cosmosDatabaseName
    cosmosContainerName: cosmosContainerName
    docintelName: docintelName
    principalId: app.outputs.principalId
  }
}

output resourceGroup string = group.name
output functionAppName string = app.outputs.functionAppName
output apiBaseUrl string = app.outputs.apiBaseUrl
output staticSiteName string = app.outputs.staticSiteName
output siteUrl string = app.outputs.siteUrl
