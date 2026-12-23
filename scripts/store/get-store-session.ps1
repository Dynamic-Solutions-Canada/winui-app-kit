<#
.SYNOPSIS
Signs in to the Store submission API for one app and reads the app's submission IDs.
.DESCRIPTION
Credentials come from CI (AZURE_AD_TENANT_ID, AZURE_AD_APPLICATION_CLIENT_ID and
AZURE_AD_APPLICATION_SECRET). Makes the token request and one GET; it changes nothing.

Returns a hashtable: Api is the app's base address, Headers carries the token (never print it),
PendingId and PublishedId are the pending and last published submission IDs, each empty when there is none.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Z0-9]+$')][string]$AppId
)

$ErrorActionPreference = 'Stop'
$api = "https://manage.devcenter.microsoft.com/v1.0/my/applications/$AppId"
$token = Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$env:AZURE_AD_TENANT_ID/oauth2/token" -Body @{
    grant_type = 'client_credentials'
    client_id = $env:AZURE_AD_APPLICATION_CLIENT_ID
    client_secret = $env:AZURE_AD_APPLICATION_SECRET
    resource = 'https://manage.devcenter.microsoft.com'
}
$headers = @{ Authorization = "Bearer $($token.access_token)" }
$app = Invoke-RestMethod -Uri $api -Headers $headers

return @{
    Api = $api
    Headers = $headers
    PendingId = [string]$app.pendingApplicationSubmission.id
    PublishedId = [string]$app.lastPublishedApplicationSubmission.id
}
