// Copy to main.local.bicepparam (git-ignored) and fill in. No secrets here: those go in a
// git-ignored JSON file passed as externalSettings=@infra/settings.local.json.
using 'main.bicep'

param location = '<region>'

param sharedResourceGroup = '<shared resource group>'
param cosmosAccountName = '<cosmos account>'
param cosmosDatabaseName = '<cosmos database>'
param docintelName = '<document intelligence resource>'

param authAuthority = 'https://<subdomain>.ciamlogin.com/<tenant id>/v2.0'
param authAudience = '<API application (client) id>'

param odooMode = 'DryRun'
param budgetEmails = []
// Fixed, so that a deployment in a later month keeps the budget's original period.
param budgetStartDate = '<yyyy-MM-01>'
