// Action group (email) and an Automation runbook that stops the Function Apps tagged
// budget-guard=true once the monthly budget is spent. The runbook runs every 6 hours, about
// 2 minutes of job time a day, inside the 500 free minutes a month. Cost data lags by hours,
// so this is not a hard cap, and only Function Apps are stopped.

param location string
param prefix string
param actionGroupShortName string
param alertEmails array
param budgetName string

@description('URL the runbook script is imported from. Empty: the script is uploaded separately (see README).')
param runbookUri string = ''

@description('Base time for the schedule; defaults to an hour after the deployment.')
param scheduleStart string = dateTimeAdd(utcNow(), 'PT1H')

resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: '${prefix}-budget'
  location: 'global'
  properties: {
    groupShortName: actionGroupShortName
    enabled: true
    emailReceivers: [
      for (email, index) in alertEmails: {
        name: 'email-${index}'
        emailAddress: email
        useCommonAlertSchema: true
      }
    ]
  }
}

resource automation 'Microsoft.Automation/automationAccounts@2023-11-01' = {
  name: '${prefix}-automation'
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    sku: {
      name: 'Basic'
    }
    publicNetworkAccess: true
  }
}

resource runbook 'Microsoft.Automation/automationAccounts/runbooks@2023-11-01' = {
  parent: automation
  name: 'stop-function-apps'
  location: location
  properties: union(
    {
      runbookType: 'PowerShell72'
      logProgress: false
      logVerbose: false
    },
    empty(runbookUri) ? {} : { publishContentLink: { uri: runbookUri } }
  )
}

resource schedule 'Microsoft.Automation/automationAccounts/schedules@2023-11-01' = {
  parent: automation
  name: 'every-6-hours'
  properties: {
    frequency: 'Hour'
    interval: 6
    startTime: scheduleStart
    timeZone: 'UTC'
  }
}

resource jobSchedule 'Microsoft.Automation/automationAccounts/jobSchedules@2023-11-01' = {
  parent: automation
  name: guid(automation.id, runbook.name, schedule.name)
  properties: {
    runbook: {
      name: runbook.name
    }
    schedule: {
      name: schedule.name
    }
    parameters: {
      BudgetName: budgetName
    }
  }
}

// Email when a guard job fails, so a broken guard is not silent. One metric time series,
// about $0.10 a month.
resource jobFailedAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: '${prefix}-budget-guard-failed'
  location: 'global'
  properties: {
    description: 'The stop-function-apps runbook failed: the budget guard is not working.'
    severity: 2
    enabled: true
    scopes: [automation.id]
    evaluationFrequency: 'PT1H'
    windowSize: 'PT6H'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'failed-jobs'
          criterionType: 'StaticThresholdCriterion'
          metricNamespace: 'Microsoft.Automation/automationAccounts'
          metricName: 'TotalJob'
          dimensions: [
            { name: 'Runbook', operator: 'Include', values: [runbook.name] }
            { name: 'Status', operator: 'Include', values: ['Failed'] }
          ]
          operator: 'GreaterThan'
          threshold: 0
          timeAggregation: 'Total'
        }
      ]
    }
    actions: [{ actionGroupId: actionGroup.id }]
  }
}

output actionGroupId string = actionGroup.id
output automationPrincipalId string = automation.identity.principalId
