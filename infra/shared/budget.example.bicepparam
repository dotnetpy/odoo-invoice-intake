// Copy to budget.local.bicepparam (git-ignored) and fill in.
using 'budget.bicep'

param automationLocation = '<region>'

param sharedResourceGroup = '<shared resource group>'
param prefix = '<name prefix of the guard resources>'
param actionGroupShortName = '<at most 12 characters>'
param alertEmails = ['<you@example.invalid>']
param budgetStartDate = '<yyyy-MM-01>'
