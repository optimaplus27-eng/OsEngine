# Query live exchange health via OsEngine MCP API.
param(
    [string]$Url = "http://localhost:6500/api/v1/mcp",
    [string]$ApiKey = "osengine-mcp-default-key"
)

$headers = @{
    "X-Api-Key" = $ApiKey
    "Content-Type" = "application/json"
}

$body = @{
    jsonrpc = "2.0"
    method  = "tools/call"
    params  = @{
        name      = "server_management_get_health"
        arguments = @{}
    }
    id = 1
} | ConvertTo-Json -Depth 6 -Compress

try {
    $response = Invoke-RestMethod -Uri $Url -Method Post -Headers $headers -Body $body -TimeoutSec 15
    if ($response.result.Content.Count -gt 0 -and $response.result.Content[0].Type -eq "text") {
        $payload = $response.result.Content[0].Text | ConvertFrom-Json
        $payload | ConvertTo-Json -Depth 8
        exit 0
    }

    $response | ConvertTo-Json -Depth 8
}
catch {
    Write-Error "MCP health check failed: $($_.Exception.Message)"
    exit 1
}
