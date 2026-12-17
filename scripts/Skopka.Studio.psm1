# Windows PowerShell 5.1 and PowerShell 7. Keep this module beside Skopka.Studio.exe.
$script:StudioExe = Join-Path $PSScriptRoot 'Skopka.Studio.exe'
$script:SessionId = [guid]::NewGuid()

if (-not ('Skopka.Studio.PasswordClientV1' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio
{
    public static class PasswordClientV1
    {
        [DllImport("kernel32.dll")]
        static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

        public static SecureString Read(string exe, string query, out string login)
        {
            login = null;
            int session = Process.GetCurrentProcess().SessionId;
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            using (process)
            {
                if (process.SessionId != session ||
                    !String.Equals(process.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                using (var pipe = new NamedPipeClientStream(".", "Skopka.Studio.password.v1." + process.Id,
                    PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
                {
                    try { pipe.Connect(2000); }
                    // The browser's native messaging hosts also run Skopka.Studio.exe without a listener.
                    catch (TimeoutException) { continue; }
                    int pid;
                    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid) || pid != process.Id || process.HasExited)
                        throw new IOException("Could not verify Studio.");
                    byte[] data = Encoding.UTF8.GetBytes(query);
                    if (data.Length > 8192) throw new ArgumentException("Request too long.");
                    pipe.Write(BitConverter.GetBytes(data.Length), 0, 4);
                    pipe.Write(data, 0, data.Length);
                    using (var reader = new BinaryReader(pipe))
                    {
                        int bytes = reader.ReadInt32();
                        if (bytes == -2) throw new IOException("Multiple matches. Use -Id for an entry or -FileId for a SOPS file.");
                        if (bytes == -1) throw new IOException("Request denied, Studio busy, or value unavailable.");
                        int length = reader.ReadInt32();
                        if (bytes <= 0 || bytes > 65536 || bytes % 2 != 0 || length < 0 || length > 65536 || length % 2 != 0)
                            throw new InvalidDataException();
                        login = Encoding.Unicode.GetString(reader.ReadBytes(length));
                        var result = new SecureString();
                        try
                        {
                            for (int i = 0; i < bytes; i += 2) result.AppendChar((char)reader.ReadUInt16());
                            result.MakeReadOnly();
                            return result;
                        }
                        catch { result.Dispose(); throw; }
                    }
                }
            }
            throw new IOException("Start the copy of Skopka Studio next to this module and enable Local API, or retry when Studio is free.");
        }
    }
}
'@
}

function Request-StudioPassword {
    param($Parameters, [bool]$Credential, [string]$Kind)
    $ErrorActionPreference = 'Stop'
    $query = @{Session = $script:SessionId.ToString(); Credential = $Credential}
    $target = $query
    if ($Kind) {
        $target = @{Kind = $Kind}
        $query.Target = $target
    }
    if ($Kind -eq 'sops') {
        if ($Parameters.ContainsKey('FileId')) {
            if ($Parameters.FileId -eq [guid]::Empty) { throw 'Supply a non-empty file ID.' }
            $target.Id = $Parameters.FileId.ToString()
        } else {
            $target.Project = $Parameters.Project
            $target.File = $Parameters.File
        }
        $target.Path = $Parameters.Path
    } elseif ($Parameters.ContainsKey('Id')) {
        $target.Id = $Parameters.Id.ToString()
    } else {
        $target.Project = $Parameters.Project
        $target.Name = $Parameters.Name
    }
    $login = ''
    Write-Verbose "Requesting access from Studio for PowerShell PID $PID"
    $password = [Skopka.Studio.PasswordClientV1]::Read($script:StudioExe, ($query | ConvertTo-Json -Compress), [ref]$login)
    if ($Credential) { return [pscredential]::new($login, $password) }
    if ($Kind -eq 'publicKey') {
        try { return [pscredential]::new('public', $password).GetNetworkCredential().Password }
        finally { $password.Dispose() }
    }
    return $password
}

function Get-SkopkaPassword {
    [CmdletBinding(DefaultParameterSetName='Name')]
    param(
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Project,
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Name,
        [Parameter(Mandatory, ParameterSetName='Id')][guid]$Id
    )
    Request-StudioPassword $PSBoundParameters $false
}

function Get-SkopkaCredential {
    [CmdletBinding(DefaultParameterSetName='Name')]
    param(
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Project,
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Name,
        [Parameter(Mandatory, ParameterSetName='Id')][guid]$Id
    )
    Request-StudioPassword $PSBoundParameters $true
}

function Get-SkopkaToken {
    [CmdletBinding(DefaultParameterSetName='Name')]
    param(
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Project,
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Name,
        [Parameter(Mandatory, ParameterSetName='Id')][guid]$Id
    )
    Request-StudioPassword $PSBoundParameters $false 'token'
}

function Get-SkopkaPublicKey {
    [CmdletBinding(DefaultParameterSetName='Name')]
    param(
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Project,
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Name,
        [Parameter(Mandatory, ParameterSetName='Id')][guid]$Id
    )
    Request-StudioPassword $PSBoundParameters $false 'publicKey'
}

function Get-SkopkaPrivateKey {
    [CmdletBinding(DefaultParameterSetName='Name')]
    param(
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Project,
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Name,
        [Parameter(Mandatory, ParameterSetName='Id')][guid]$Id
    )
    Request-StudioPassword $PSBoundParameters $false 'privateKey'
}

function Get-SkopkaSopsSecret {
    [CmdletBinding(DefaultParameterSetName='Name')]
    param(
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$Project,
        [Parameter(Mandatory, ParameterSetName='Name')][ValidateNotNullOrEmpty()][string]$File,
        [Parameter(Mandatory, ParameterSetName='Id')][Alias('Id')][guid]$FileId,
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Path
    )
    Request-StudioPassword $PSBoundParameters $false 'sops'
}

Export-ModuleMember -Function Get-SkopkaPassword, Get-SkopkaCredential, Get-SkopkaToken, Get-SkopkaPublicKey, Get-SkopkaPrivateKey, Get-SkopkaSopsSecret
