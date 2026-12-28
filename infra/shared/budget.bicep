// Subscription cost guardrails:
// - a monthly budget with alerts at 50/80/100% actual and 100% forecasted;
// - a scheduled Automation runbook that stops the tagged Function Apps once the budget is spent;
// - a daily cost anomaly alert.
// Deploy at subscription scope:
//   az deployment sub create -l <region> -f infra/shared/budget.bicep -p infra/shared/budget.local.bicepparam
targetScope = 'subscription'

@description('Automation account region: Free Trial subscriptions allow only a few regions.')
param automationLocation string

@description('Resource group for the action group and the Automation account (the shared one).')
param sharedResourceGroup string

@description('Name prefix of the guard resources.')
param prefix string

@description('Short name of the action group, at most 12 characters.')
@maxLength(12)
param actionGroupShortName string

@description('Name shown for the cost anomaly alert.')
param anomalyDisplayName string = '${prefix} cost anomaly'

@description('Monthly budget in the billing currency.')
param budgetAmount int = 1

@description('Alert recipients, kept in the git-ignored parameter file.')
param alertEmails array

@description('First day of the budget, yyyy-MM-01. Fixed, so that later deployments keep the same period.')
param budgetStartDate string

@description('URL the runbook script is imported from. Empty: the script is uploaded separately (see README).')
param runbookUri string = ''

module guard 'modules/budget-guard.bicep' = {
  name: 'budget-guard'
  scope: resourceGroup(sharedResourceGroup)
  params: {
    location: automationLocation
    prefix: prefix
    actionGroupShortName: actionGroupShortName
    alertEmails: alertEmails
    runbookUri: runbookUri
    budgetName: '${prefix}-monthly'
  }
}

var thresholds = {
  actual50: { threshold: 50, type: 'Actual' }
  actual80: { threshold: 80, type: 'Actual' }
  actual100: { threshold: 100, type: 'Actual' }
  forecast100: { threshold: 100, type: 'Forecasted' }
}

resource budget 'Microsoft.Consumption/budgets@2023-11-01' = {
  name: '${prefix}-monthly'
  properties: {
    category: 'Cost'
    amount: budgetAmount
    timeGrain: 'Monthly'
    timePeriod: {
      startDate: budgetStartDate
    }
    notifications: toObject(items(thresholds), item => item.key, item => {
      enabled: true
      operator: 'GreaterThanOrEqualTo'
      threshold: item.value.threshold
      thresholdType: item.value.type
      contactEmails: alertEmails
      contactGroups: [guard.outputs.actionGroupId]
    })
  }
}

// The runbook reads the budget and stops sites: Cost Management Reader and Website Contributor.
var roles = {
  costReader: '72fafb9e-0641-4937-9268-a91bfd8191a3'
  websiteContributor: 'de139f84-1756-47ae-9be6-808fbbe84772'
}

resource runbookRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for role in items(roles): {
    name: guid(subscription().id, sharedResourceGroup, prefix, 'automation', role.value)
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', role.value)
      principalId: guard.outputs.automationPrincipalId
      principalType: 'ServicePrincipal'
    }
  }
]

// Daily anomaly alert on the subscription's cost, a free Cost Management feature.
resource anomalyAlert 'Microsoft.CostManagement/scheduledActions@2023-11-01' = {
  name: '${prefix}-cost-anomaly'
  kind: 'InsightAlert'
  properties: {
    displayName: anomalyDisplayName
    status: 'Enabled'
    viewId: '${subscription().id}/providers/Microsoft.CostManagement/views/ms:DailyAnomalyByResourceGroup'
    notification: {
      to: alertEmails
      subject: 'Cost anomaly detected'
    }
    schedule: {
      frequency: 'Daily'
      startDate: '${budgetStartDate}T00:00:00Z'
      endDate: '${dateTimeAdd('${budgetStartDate}T00:00:00Z', 'P5Y', 'yyyy-MM-dd')}T00:00:00Z' // at most 5 years
    }
  }
}
