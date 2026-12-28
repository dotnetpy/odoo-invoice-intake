<#
.SYNOPSIS
    Stops every Function App tagged budget-guard=true once the monthly budget is spent.

.DESCRIPTION
    Runs in Azure Automation (PowerShell 7.2) with the account's managed identity, which
    holds Cost Management Reader and Website Contributor. Idempotent: already stopped apps
    are skipped. Restart manually after reviewing costs.

    The budget is read with the Consumption REST API (Invoke-AzRestMethod) instead of
    Get-AzConsumptionBudget: the Az.Billing cmdlet calls an old Budgets API version that
    Azure now answers with 422 UnprocessableEntity.

    This is NOT a hard spending cap: cost data arrives hours late and only Function Apps
    are stopped (storage, Cosmos DB and the rest keep running and billing).

    Any failure throws, so the job ends as Failed and the failure alert fires.

.PARAMETER BudgetName
    Subscription budget to compare against (Microsoft.Consumption/budgets).

.PARAMETER DryRun
    List what would be stopped; never stop anything.

.PARAMETER AssumeOverBudget
    Act as if the budget were spent (to test the stop path). Combine with -DryRun to
    simulate, or with -ResourceGroupName to stop one environment for a test.

.PARAMETER ResourceGroupName
    Only consider tagged apps in this resource group.
#>
param(
    [Parameter(Mandatory = $true)]
    [string] $BudgetName,

    [bool] $DryRun = $false,

    [bool] $AssumeOverBudget = $false,

    [string] $ResourceGroupName = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Budgets API version documented for GET (learn.microsoft.com/rest/api/consumption/budgets/get).
$BudgetsApiVersion = '2024-08-01'

Connect-AzAccount -Identity | Out-Null
$subscriptionId = (Get-AzContext).Subscription.Id
if (-not $subscriptionId) {
    throw 'No subscription in the managed identity context.'
}

function Get-Budget {
    param([string] $Name)
    $path = "/subscriptions/$subscriptionId/providers/Microsoft.Consumption/budgets/$Name" +
        "?api-version=$BudgetsApiVersion"
    $response = Invoke-AzRestMethod -Method GET -Path $path
    # Invoke-AzRestMethod does not throw on 4xx/5xx: check the status explicitly.
    if ($response.StatusCode -ne 200) {
        throw "Budget '$Name': HTTP $($response.StatusCode) from the Consumption API: $($response.Content)"
    }
    $properties = ($response.Content | ConvertFrom-Json).properties
    $limit = $properties.amount
    $spent = if ($properties.PSObject.Properties['currentSpend']) { $properties.currentSpend.amount } else { $null }
    # Missing values must never be read as zero: that would hide an overspend.
    if ($null -eq $limit) {
        throw "Budget '$Name' has no amount."
    }
    if ($null -eq $spent) {
        throw "Budget '$Name' has no currentSpend yet; cannot decide."
    }
    [pscustomobject] @{
        Spent = [decimal] $spent
        Limit = [decimal] $limit
        Unit  = $properties.currentSpend.unit
    }
}

$budget = Get-Budget -Name $BudgetName
Write-Output "Budget '$BudgetName': spent $($budget.Spent) of $($budget.Limit) $($budget.Unit)"

$overBudget = $budget.Spent -ge $budget.Limit
if (-not $overBudget -and -not $AssumeOverBudget) {
    Write-Output 'Within budget; nothing to do.'
    return
}
if ($AssumeOverBudget -and -not $overBudget) {
    Write-Output 'AssumeOverBudget: acting as if the budget were spent (test).'
}

$apps = @(Get-AzResource -ResourceType 'Microsoft.Web/sites' -TagName 'budget-guard' -TagValue 'true')
if ($ResourceGroupName) {
    $apps = @($apps | Where-Object { $_.ResourceGroupName -eq $ResourceGroupName })
}
if ($apps.Count -eq 0) {
    Write-Output 'No Function App tagged budget-guard=true; nothing to stop.'
    return
}

foreach ($app in $apps) {
    $site = Get-AzWebApp -ResourceGroupName $app.ResourceGroupName -Name $app.Name
    if ($site.State -eq 'Stopped') {
        Write-Output "Already stopped: $($app.Name)"
        continue
    }
    if ($DryRun) {
        Write-Output "Would stop (dry run): $($app.Name) in $($app.ResourceGroupName)"
        continue
    }
    Stop-AzWebApp -ResourceGroupName $app.ResourceGroupName -Name $app.Name | Out-Null
    Write-Output "Stopped: $($app.Name) in $($app.ResourceGroupName)"
}
