// Shared resources, one of each per subscription because of their free tiers:
// - Cosmos DB with the free tier (only one free-tier account per subscription);
// - Document Intelligence F0 (only one F0 per subscription).
// Deploy to the shared resource group:
//   az deployment group create -g <shared resource group> -f infra/shared/shared.bicep -p infra/shared/shared.local.bicepparam

@description('Region of both resources.')
param location string

@description('Cosmos DB account name.')
param cosmosAccountName string

@description('Cosmos DB database name.')
param cosmosDatabaseName string

@description('Document Intelligence resource name (also its custom subdomain).')
param docintelName string

@description('Database throughput shared by every container (RU/s). The free tier covers 1000 RU/s.')
@maxValue(1000)
param databaseThroughput int = 1000

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: cosmosAccountName
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    enableFreeTier: true // honoured only when the account is created
    capacity: {
      totalThroughputLimit: 1000 // the account can never be provisioned above the free tier
    }
    locations: [
      {
        locationName: location
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    backupPolicy: {
      type: 'Periodic'
      periodicModeProperties: {
        backupIntervalInMinutes: 240
        backupRetentionIntervalInHours: 8
        backupStorageRedundancy: 'Local'
      }
    }
    enableAutomaticFailover: false
    enableMultipleWriteLocations: false
    disableLocalAuth: false
    minimalTlsVersion: 'Tls12'
  }
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: cosmos
  name: cosmosDatabaseName
  properties: {
    resource: {
      id: cosmosDatabaseName
    }
    options: {
      throughput: databaseThroughput
    }
  }
}

resource docintel 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: docintelName
  location: location
  kind: 'FormRecognizer'
  sku: {
    name: 'F0'
  }
  properties: {
    customSubDomainName: docintelName
    publicNetworkAccess: 'Enabled'
  }
}

output cosmosAccountName string = cosmos.name
output cosmosDatabaseName string = database.name
output docintelName string = docintel.name
