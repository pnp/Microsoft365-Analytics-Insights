using namespace System.Security.Cryptography

# Windows PowerShell's ConvertFrom-Json silently drops duplicate keys. The
# Framework JSON reader exposes each decoded name, including escaped aliases.
function ConvertFrom-InstallerElement($Node) {
    switch ($Node.Attribute('type').Value) {
        'object' {
            if ($Node.Attribute('__type')) { throw 'Unexpected type metadata' }
            $object = [hashtable]::new([StringComparer]::Ordinal)
            foreach ($child in $Node.Elements()) {
                $name = if ($child.Attribute('item')) { $child.Attribute('item').Value } else { $child.Name.LocalName }
                $object.Add($name, (ConvertFrom-InstallerElement $child))
            }
            return $object
        }
        'array' {
            $items = [Collections.Generic.List[object]]::new()
            foreach ($child in $Node.Elements()) { $items.Add((ConvertFrom-InstallerElement $child)) }
            return ,$items.ToArray()
        }
        'string' { return $Node.Value }
        'boolean' { return [bool]::Parse($Node.Value) }
        'number' {
            if ($Node.Value -notmatch '\A-?(0|[1-9][0-9]*)(\.[0-9]+)?(e[+-]?[0-9]+)?\z') { throw 'Invalid number' }
            if ($Node.Value -match '[.e]') { return [double]$Node.Value }
            return [long]$Node.Value
        }
        'null' { return $null }
        default { throw 'Unexpected JSON value' }
    }
}

function Read-InstallerJson([byte[]] $Bytes, [string] $Description) {
    try {
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($Bytes).TrimStart([char]0xFEFF)
        if ($PSVersionTable.PSEdition -eq 'Desktop') {
            # The Framework reader otherwise permits trailing commas.
            if (($text -replace '"(?>[^"\\]+|\\.)*"', '""') -match ',\s*[\]}]') { throw 'Trailing comma' }
            $limits = [Xml.XmlDictionaryReaderQuotas]::new()
            $limits.MaxDepth = 64
            $limits.MaxStringContentLength = 4MB
            $reader = [Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader([Text.Encoding]::UTF8.GetBytes($text), $limits)
            try { $root = [Xml.Linq.XElement]::Load($reader, [Xml.Linq.LoadOptions]::PreserveWhitespace) }
            finally { $reader.Dispose() }
            $result = ConvertFrom-InstallerElement $root
        } else {
            $options = [Text.Json.JsonDocumentOptions]::new()
            $options.AllowDuplicateProperties = $false
            [Text.Json.JsonDocument]::Parse($text, $options).Dispose()
            $result = ConvertFrom-Json -InputObject $text -AsHashtable -NoEnumerate -DateKind String
        }
        if ($result -isnot [hashtable]) { throw 'Not an object' }
        # The Windows reader binds case-insensitively; never show a different target from the one it would use.
        $settings = if ($result['SolutionConfig']) { $result['SolutionConfig']['ImportTaskSettings'] }
        foreach ($section in $result, $result['InstallerAccount'], $result['ActivityAccount'], $result['Subscription'],
            $result['SolutionConfig'], $settings, $result['NetworkConfig']) {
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

function Get-InstallerMac([byte[]] $Key, [byte[]] $Message) {
    $hmac = [HMACSHA256]::new($Key)
    try { return ,$hmac.ComputeHash($Message) } finally { $hmac.Dispose() }
}

# StringCipher v2: authenticate the version, salt, IV and ciphertext before decrypting.
function Read-InstallerSecret($Value, [securestring] $Password) {
    if ($null -eq $Value -or $Value -ceq '') { return }
    if ($Value -isnot [string] -or !$Value.StartsWith('v2:', [StringComparison]::Ordinal)) {
        throw 'Unsupported secret format. For legacy files, save a new copy with the current Windows installer.'
    }
    $master = $authKey = $key = $plain = $aes = $decryptor = $null
    try {
        $bytes = [Convert]::FromBase64String($Value.Substring(3))
        $length = $bytes.Length - 64
        if ($length -lt 16 -or $length % 16) { throw 'Invalid length' }
        $passphrase = [Net.NetworkCredential]::new('', $Password).Password
        $salt = [byte[]]$bytes[0..15]
        if ($PSVersionTable.PSEdition -eq 'Desktop') {
            $kdf = [Rfc2898DeriveBytes]::new($passphrase, $salt, 600000, [HashAlgorithmName]::SHA256)
            try { $master = $kdf.GetBytes(32) } finally { $kdf.Dispose() }
        } else {
            $master = [Rfc2898DeriveBytes]::Pbkdf2($passphrase, $salt, 600000, [HashAlgorithmName]::SHA256, 32)
        }
        $authKey = Get-InstallerMac $master ([Text.Encoding]::ASCII.GetBytes('StringCipher.v2.authentication'))
        $message = [byte[]]::new($length + 34)
        [Text.Encoding]::ASCII.GetBytes('v2').CopyTo($message, 0)
        [Array]::Copy($bytes, 0, $message, 2, $length + 32)
        $tag = Get-InstallerMac $authKey $message
        $stored = [byte[]]$bytes[-32..-1]
        if ($PSVersionTable.PSEdition -eq 'Desktop') {
            # As in StringCipher.FixedTimeEquals, compare all 32 bytes before deciding.
            $difference = 0
            for ($i = 0; $i -lt 32; $i++) { $difference = $difference -bor ($tag[$i] -bxor $stored[$i]) }
            if ($difference) { throw 'Invalid tag' }
        } elseif (![CryptographicOperations]::FixedTimeEquals($tag, $stored)) { throw 'Invalid tag' }
        $key = Get-InstallerMac $master ([Text.Encoding]::ASCII.GetBytes('StringCipher.v2.encryption'))
        $aes = [Aes]::Create()
        $aes.Mode = [CipherMode]::CBC
        $aes.Padding = [PaddingMode]::PKCS7
        $decryptor = $aes.CreateDecryptor($key, [byte[]]$bytes[16..31])
        $plain = $decryptor.TransformFinalBlock($bytes, 32, $length)
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($plain)
        if ($text -match '[\p{Cc}\uFFFD]') { throw 'Invalid text' }
        if ($text.Length) { return [Net.NetworkCredential]::new('', $text).SecurePassword }
    } catch {
        throw 'Cannot open saved secrets. Check the configuration password and file integrity.'
    } finally {
        if ($decryptor) { $decryptor.Dispose() }
        if ($aes) { $aes.Dispose() }
        foreach ($buffer in $master, $authKey, $key, $plain) {
            if ($null -ne $buffer) { [Array]::Clear($buffer, 0, $buffer.Length) }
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
    $network = if ($data['NetworkConfig'] -and $data.NetworkConfig['Enabled'] -and !$data.NetworkConfig['AllowPublicAccess']) {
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
        if ($unused) { $unused.Dispose() }
        return @{
            Version = $version; Environment = $environment; Subscription = $data.Subscription.SubId; Group = $data.ResourceGroupName
            App = $data.AppServiceWebAppName; Server = $data.SQLServerName; Database = $data.SQLServerDatabaseName
            SqlAuth = $auth; SqlLogin = $data['SQLServerAdminUsername']; SqlPassword = $sqlPassword
            Tenant = $account.DirectoryId; Client = $account.ClientId; InstallerSecret = $installerSecret
            Imports = $imports; ImportNames = $labels[$imports]; Network = $network
        }
    } catch {
        if ($installerSecret) { $installerSecret.Dispose() }
        if ($sqlPassword) { $sqlPassword.Dispose() }
        throw
    } finally {
        if ($prompted -and $Password) { $Password.Dispose() }
    }
}

function Get-InstallerWebOptions([int] $Timeout = 60) {
    $request = @{ MaximumRedirection = 0; Verbose = $false; Debug = $false; ErrorAction = 'Stop' }
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        $request.UseBasicParsing = $true
        $request.TimeoutSec = $Timeout
    } else {
        $request.ConnectionTimeoutSeconds = 60
        $request.OperationTimeoutSeconds = $Timeout
    }
    return $request
}

function Get-InstallerToken($Config, [ValidateSet('management.azure.com','database.windows.net')] $Resource) {
    $form = @{
        grant_type = 'client_credentials'; scope = "https://$Resource/.default"
        client_id = $Config.Client; client_secret = [Net.NetworkCredential]::new('', $Config.InstallerSecret).Password
    }
    try {
        $request = Get-InstallerWebOptions
        $token = Invoke-RestMethod @request -Method Post -Uri "https://login.microsoftonline.com/$($Config.Tenant)/oauth2/v2.0/token" `
            -Body $form -ContentType 'application/x-www-form-urlencoded'
        if (!$token.access_token) { throw 'No token' }
        return $token.access_token
    } catch {
        throw 'Entra authentication failed. Check the installer app registration, secret expiry and HTTPS access to login.microsoftonline.com.'
    } finally { $form.Clear() }
}
