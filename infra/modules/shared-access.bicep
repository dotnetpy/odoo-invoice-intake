// In the shared resource group: one new container in the existing shared-throughput database
// (no throughput of its own, so no extra RU/s), and data access for the Odoo Invoice Intake identity.
// The accounts' capacity, settings and keys are not changed.

param cosmosAccountName string
param cosmosDatabaseName string
param cosmosContainerName string
param docintelName string
param principalId string

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' existing = {
  name: cosmosAccountName
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' existing = {
  parent: cosmos
  name: cosmosDatabaseName
}

resource container 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: database
  name: cosmosContainerName
  properties: {
    resource: {
      id: cosmosContainerName
      partitionKey: {
        paths: ['/kind'] // CosmosStores.PartitionKeyPath
        kind: 'Hash'
      }
    }
  }
}

// Cosmos DB Built-in Data Contributor, limited to the Odoo Invoice Intake container.
resource dataContributor 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-11-15' = {
  parent: cosmos
  name: guid(cosmos.id, container.id, principalId)
  properties: {
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    principalId: principalId
    scope: '${cosmos.id}/dbs/${cosmosDatabaseName}/colls/${cosmosContainerName}'
  }
}

resource docintel 'Microsoft.CognitiveServices/accounts@2024-10-01' existing = {
  name: docintelName
}

var cognitiveServicesUser = 'a97b65f3-24c7-4388-baec-2e87135dc908'

resource docintelUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(docintel.id, principalId, cognitiveServicesUser)
  scope: docintel
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', cognitiveServicesUser)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}
