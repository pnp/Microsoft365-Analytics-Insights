using namespace System.Security.Cryptography

function Read-InstallerJson([byte[]] $Bytes, [string] $Description) {
    try {
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($Bytes).TrimStart([char]0xFEFF)
        $options = [Text.Json.JsonDocumentOptions]::new()
        $options.AllowDuplicateProperties = $false
        [Text.Json.JsonDocument]::Parse($text, $options).Dispose()
        $result = ConvertFrom-Json -InputObject $text -AsHashtable -NoEnumerate -DateKind String
        if ($result -isnot [hashtable]) { throw 'Not an object' }
        # The Windows reader binds case-insensitively; never show a different target from the one it would use.
        foreach ($section in $result, $result['InstallerAccount'], $result['ActivityAccount'], $result['Subscription'],
            $result['SolutionConfig'], $result['SolutionConfig']?['ImportTaskSettings'], $result['NetworkConfig']) {
            if ($null -eq $section) { continue }
            $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($name in $section.psbase.Keys) {
                if (!$names.Add($name)) { throw 'Ambiguous field' }
            }
        }
        return $result
    } catch {
        throw "Invalid $Description. Expected a UTF-8 JSON object with unique fields."
    }
}

# StringCipher v2: authenticate the version, salt, IV and ciphertext before decrypting.
function Read-InstallerSecret($Value, [securestring] $Password) {
    if ($null -eq $Value -or $Value -ceq '') { return }
    if ($Value -isnot [string] -or !$Value.StartsWith('v2:', [StringComparison]::Ordinal)) {
        throw 'Unsupported secret format. For legacy files, save a new copy with the current Windows installer.'
    }
    $master = $authKey = $key = $plain = $aes = $null
    try {
        $bytes = [Convert]::FromBase64String($Value.Substring(3))
        $length = $bytes.Length - 64
        if ($length -lt 16 -or $length % 16) { throw 'Invalid length' }
        $master = [Rfc2898DeriveBytes]::Pbkdf2(
            [Net.NetworkCredential]::new('', $Password).Password, [byte[]]$bytes[0..15],
            600000, [HashAlgorithmName]::SHA256, 32)
        $authKey = [HMACSHA256]::HashData($master, [Text.Encoding]::ASCII.GetBytes('StringCipher.v2.authentication'))
        $message = [Text.Encoding]::ASCII.GetBytes('v2') + $bytes[0..($length + 31)]
        $tag = [HMACSHA256]::HashData($authKey, [byte[]]$message)
        if (![CryptographicOperations]::FixedTimeEquals($tag, [byte[]]$bytes[-32..-1])) { throw 'Invalid tag' }
        $key = [HMACSHA256]::HashData($master, [Text.Encoding]::ASCII.GetBytes('StringCipher.v2.encryption'))
        $aes = [Aes]::Create()
        $aes.Key = $key
        $plain = $aes.DecryptCbc([byte[]]$bytes[32..($length + 31)], [byte[]]$bytes[16..31], [PaddingMode]::PKCS7)
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($plain)
        if ($text -match '[\p{Cc}\uFFFD]') { throw 'Invalid text' }
        if ($text.Length) { return [Net.NetworkCredential]::new('', $text).SecurePassword }
    } catch {
        throw 'Cannot open saved secrets. Check the configuration password and file integrity.'
    } finally {
        $null = ${aes}?.Dispose()
        foreach ($buffer in $master, $authKey, $key, $plain) {
            if ($null -ne $buffer) { [CryptographicOperations]::ZeroMemory($buffer) }
        }
    }
}

function Read-AnalyticsConfiguration([string] $Path, [securestring] $Password) {
    $file = Get-Item -LiteralPath $Path
    if ($file -isnot [IO.FileInfo] -or $file.Length -gt 4MB) { throw 'Select a saved installer JSON file up to 4 MB.' }
    $data = Read-InstallerJson ([IO.File]::ReadAllBytes($file.FullName)) 'installer configuration'
    $version = $data['ConfigSchemaVersion']
    if ($version -isnot [string] -or $version -notmatch '\A3\.[678]\.0\z') {
        throw 'Expected Windows installer configuration 3.6.0 through 3.8.0. Do not edit its version number.'
    }
    foreach ($field in 'InstallerAccount','ActivityAccount','Subscription','SolutionConfig') {
        if ($data[$field] -isnot [hashtable]) { throw "Missing or invalid configuration section: $field." }
    }
    $account = $data.InstallerAccount
    $runtime = $data.ActivityAccount
    if ('Secret' -in $account.psbase.Keys -or 'Secret' -in $runtime.psbase.Keys -or 'SQLServerAdminPassword' -in $data.psbase.Keys) {
        throw 'Plaintext credentials are not supported. Use the saved Windows installer file.'
    }
    $ids = @{ 'Subscription.SubId' = $data.Subscription['SubId']; 'InstallerAccount.DirectoryId' = $account['DirectoryId']
              'InstallerAccount.ClientId' = $account['ClientId'] }
    foreach ($field in $ids.Keys) {
        $id = [guid]::Empty
        if ($ids[$field] -isnot [string] -or ![guid]::TryParseExact($ids[$field], 'D', [ref]$id) -or
            $id -eq [guid]::Empty -or $ids[$field] -ne $id.ToString('D')) {
            throw "Expected a non-empty GUID for $field."
        }
    }
    $patterns = @{
        ResourceGroupName = '\A[-\w.()]{1,90}(?<!\.)\z'
        AppServiceWebAppName = '\A[a-zA-Z0-9][a-zA-Z0-9-]{0,58}[a-zA-Z0-9]\z'
        SQLServerName = '\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z'
        SQLServerDatabaseName = '\A(?!\s)[^\p{C}<>*%:&\\/?]{1,128}(?<![.\s])\z'
    }
    foreach ($field in $patterns.Keys) {
        if ($data[$field] -isnot [string] -or $data[$field] -cnotmatch $patterns[$field]) {
            throw "Missing or invalid $field. Check the saved deployment target."
        }
    }
    if ($data.SQLServerDatabaseName -in 'master','model','msdb','tempdb') { throw 'Select the analytics database, not a system database.' }
    $auth = $data['SqlAuthMode']
    if ($auth -isnot [string] -or $auth -cnotin 'SqlLogin','EntraId') { throw 'Expected SqlAuthMode SqlLogin or EntraId.' }
    if ($data['EnvironmentType'] -isnot [long] -or $data.EnvironmentType -notin 0,1) {
        throw 'Expected EnvironmentType 0 (Testing) or 1 (Production).'
    }
    $environment = if ($data.EnvironmentType -eq 1) { 'Production' } else { 'Testing' }
    $flags = $data.SolutionConfig['ImportTaskSettings']
    if ($flags -isnot [hashtable]) { throw 'Missing SolutionConfig.ImportTaskSettings.' }
    $labels = @{
        Calls = 'Teams calls'; GraphUsersMetadata = 'User metadata'; GraphUsageReports = 'Microsoft 365 usage reports'
        GraphTeams = 'Teams'; ActivityLog = 'Activity log'; WebTraffic = 'SharePoint web traffic'
        SentEmails = 'Sent email'; Copilot = 'Copilot audit events'; ImportPowerPlatform = 'Power Platform'
        GraphCopilotUsageReports = 'Copilot usage reports'; Agent365PackageCatalog = 'Agent 365 package catalog'
        CopilotInteractionHistory = 'Copilot interaction history'; ImportDlp = 'Data loss prevention'
        CopilotStudioCredits = 'Copilot Studio credits'; AzureCostManagement = 'Azure costs'; CopilotCostManagement = 'Copilot costs'
    }
    $imports = @(foreach ($name in $flags.psbase.Keys) {
        if ($name -cnotin $labels.Keys -or $flags[$name] -isnot [bool]) {
            throw 'Expected supported Boolean workload switches in ImportTaskSettings.'
        }
        if ($flags[$name]) { $name }
    })
    if (!$imports.Count) { throw 'No imports selected. Check Workloads in the Windows installer.' }
    if ($flags['Calls'] -and ($data['ServiceBusEnabled'] -isnot [bool] -or !$data['ServiceBusEnabled'])) {
        throw 'Teams calls require Service Bus.'
    }
    if ($data['NetworkConfig'] -and ($data.NetworkConfig['Enabled'] -isnot [bool] -or
        $data.NetworkConfig['AllowPublicAccess'] -isnot [bool])) { throw 'Check NetworkConfig in the saved file.' }
    $network = if ($data['NetworkConfig']?['Enabled'] -and !$data.NetworkConfig['AllowPublicAccess']) {
        'Private access: check private DNS and routing from this host'
    } else { 'Check SQL firewall and SCM access from this host' }

    if (!$account['SecretHash']) { throw 'InstallerAccount.SecretHash is missing. A redacted install log is not a saved configuration.' }
    $prompted = $null -eq $Password
    if ($prompted) { $Password = Read-Host 'Windows installer configuration password' -AsSecureString }
    $installerSecret = $sqlPassword = $null
    try {
        $installerSecret = Read-InstallerSecret $account.SecretHash $Password
        if (!$installerSecret) { throw 'Installer account secret is empty.' }
        $sqlPassword = Read-InstallerSecret $data['SQLServerAdminPasswordHash'] $Password
        # Validate every saved field like LoadFromJson, but never use the runtime identity for deployment.
        $unused = Read-InstallerSecret $runtime['SecretHash'] $Password
        $null = ${unused}?.Dispose()
        return @{
            Version = $version; Environment = $environment; Subscription = $data.Subscription.SubId; Group = $data.ResourceGroupName
            App = $data.AppServiceWebAppName; Server = $data.SQLServerName; Database = $data.SQLServerDatabaseName
            SqlAuth = $auth; SqlLogin = $data['SQLServerAdminUsername']; SqlPassword = $sqlPassword
            Tenant = $account.DirectoryId; Client = $account.ClientId; InstallerSecret = $installerSecret
            Imports = $imports; ImportNames = $labels[$imports]; Network = $network
        }
    } catch {
        $null = ${installerSecret}?.Dispose()
        $null = ${sqlPassword}?.Dispose()
        throw
    } finally {
        if ($prompted) { $null = ${Password}?.Dispose() }
    }
}

function Get-InstallerToken($Config, [ValidateSet('management.azure.com','database.windows.net')] $Resource) {
    $form = @{
        grant_type = 'client_credentials'; scope = "https://$Resource/.default"
        client_id = $Config.Client; client_secret = [Net.NetworkCredential]::new('', $Config.InstallerSecret).Password
    }
    try {
        $token = Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$($Config.Tenant)/oauth2/v2.0/token" `
            -Body $form -ContentType 'application/x-www-form-urlencoded' -MaximumRedirection 0 `
            -ConnectionTimeoutSeconds 60 -OperationTimeoutSeconds 60 -Verbose:$false -Debug:$false -ErrorAction Stop
        if (!$token.access_token) { throw 'No token' }
        return $token.access_token
    } catch {
        throw 'Entra authentication failed. Check the installer app registration, secret expiry and HTTPS access to login.microsoftonline.com.'
    } finally { $form.Clear() }
}
