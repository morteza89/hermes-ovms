$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'HermesOvms-DeveloperPreview-2026.5.0-v1'
if (-not ('PreviewEvidence.Metadata' -as [type])) {
    Add-Type -Namespace PreviewEvidence -Name Metadata -MemberDefinition @'
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct Info {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
    public static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out Info info);
'@
}
foreach ($leaf in 'transaction-ovms.json','transaction-1bf89d7c594945ccbfeeeaa47b5989be.part') {
    $path = Join-Path $root $leaf
    $file = [IO.File]::OpenRead($path)
    try {
        $info = New-Object PreviewEvidence.Metadata+Info
        if (-not [PreviewEvidence.Metadata]::GetFileInformationByHandle($file.SafeFileHandle,[ref]$info)) { throw 'Cannot inspect file handle.' }
        $ticks = [Convert]::ToInt64(('{0:X8}{1:X8}' -f $info.CreatedHigh,$info.CreatedLow),16)
        $hash = [Security.Cryptography.SHA256]::Create()
        try { $digest = [BitConverter]::ToString($hash.ComputeHash($file)).Replace('-','') } finally { $hash.Dispose() }
        [pscustomobject]@{
            Name=$leaf; Volume=('{0:X8}' -f $info.Volume); FileID=('{0:X8}{1:X8}' -f $info.IndexHigh,$info.IndexLow)
            CreatedFileTime=$ticks; CreatedHex=('{0:X16}' -f $ticks); CreatedUTC=[DateTime]::FromFileTimeUtc($ticks).ToString('o')
            Bytes=$file.Length; Links=$info.Links; SHA256=$digest; Receipt=(Get-Content -LiteralPath $path -Stream hermes-transaction -Raw)
        } | Format-List
        if ($leaf -eq 'transaction-ovms.json') { (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).Record | Format-List }
    } finally { $file.Dispose() }
}