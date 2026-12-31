param(
    [ValidateRange(1,65535)][int]$Port = 4242
)

$project = Join-Path $PSScriptRoot '../WebUI.Blazor'
dotnet run --project $project --launch-profile WebUI.Blazor -- --Agent:Minecraft:ServerPort=$Port
