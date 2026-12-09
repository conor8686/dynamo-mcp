<#
  Builds the bridge and installs it as a Dynamo package.
  Usage:  .\install.ps1                       (Dynamo for Advance Steel 2027)
          .\install.ps1 -DynamoCore "C:\...\Core" -UserDataDir "$env:APPDATA\Dynamo\Dynamo Revit\4.0"
  Restart Dynamo afterwards: view extensions are only loaded at startup.
#>
param(
  [string]$DynamoCore  = "C:\Program Files\Autodesk\Dynamo\Dynamo Advance Steel\2027\Core",
  [string]$UserDataDir = "$env:APPDATA\Dynamo\Dynamo Advance Steel\2027\4.0"
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
dotnet build "$root\bridge\DynamoMcpBridge.csproj" -c Release -nologo -p:DynamoDir="$DynamoCore"
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$dest = Join-Path $UserDataDir "packages\DynamoMcpBridge"
New-Item -ItemType Directory -Force "$dest\bin","$dest\extra" | Out-Null
Copy-Item "$root\package\pkg.json" $dest -Force
Copy-Item "$root\package\extra\*" "$dest\extra" -Force
Copy-Item "$root\bridge\bin\Release\net10.0-windows\DynamoMcpBridge.dll" "$dest\bin" -Force
Write-Host "Installed to $dest. Restart Dynamo."
