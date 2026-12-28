function Invoke-InstallerRequest([string] $Stage, [string] $Uri, $Headers, [string] $Method = 'Get', [byte[]] $Package) {
    $timeout = if ($Package) { 1800 } else { 60 }
    $request = Get-InstallerWebOptions $timeout
    $request.Uri = $Uri
    $request.Method = $Method
    $request.Headers = $Headers
    for ($attempt = 1; ; $attempt++) {
        try {
            if ($Package) {
                return Invoke-WebRequest @request -Body $Package -ContentType 'application/zip'
            }
            return Invoke-RestMethod @request
        } catch {
            $code = if ($_.Exception.PSObject.Properties['Response'] -and $_.Exception.Response) {
                [int]$_.Exception.Response.StatusCode
            } else { 0 }
            # A lost upload or restart response is not permission to repeat the write.
            if ($Method -eq 'Get' -and $attempt -lt 3 -and $code -in 0,408,429,500,502,503,504) {
                Write-Host "  $Stage unavailable; retrying read ($attempt of 2) ..."
                Start-Sleep -Seconds (5 * $attempt)
                continue
            }
            $status = if ($code) { "HTTP $code" } else { 'no response' }
            throw "$Stage failed ($status). Check installer permissions, private DNS and HTTPS routing. If publishing started, check Kudu before retrying."
        }
    }
}

function Wait-AnalyticsDeployment([uri] $Scm, [string] $Location, $Headers, [timespan] $Timeout = [timespan]::FromMinutes(30), [string] $Deployer) {
    # Kudu can return /latest and change IDs between the temporary and final records.
    # The query string does not filter the result. Verify our unique marker in the response.
    $statusUri = [uri]::new($Scm, $Location)
    if ($statusUri.Scheme -ne 'https' -or $statusUri.Authority -ne $Scm.Authority -or $statusUri.UserInfo -or
        $statusUri.AbsolutePath -notmatch '\A/api/deployments/([a-z0-9_-]+)/?\z' -or ($Matches[1] -eq 'latest' -and !$Deployer)) {
        throw 'No deployment-specific Kudu status URL. Check deployment history before retrying; the upload may still be running.'
    }
    $id = $Matches[1]
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        $status = Invoke-InstallerRequest 'Deployment status' $statusUri.AbsoluteUri $Headers
        if (($id -eq 'latest' -and ($status.deployer -cne $Deployer -or !$status.id)) -or
            ($id -ne 'latest' -and $status.id -cne $id)) {
            throw 'Kudu returned a different deployment. Verify deployment history before retrying.'
        }
        if ($status.complete -is [bool] -and $status.complete) {
            if ([string]$status.status -ne '4') { throw 'Kudu deployment failed. Keep jobs paused and inspect the deployment log.' }
            return
        }
        if ($elapsed.Elapsed -ge $Timeout) { break }
        Start-Sleep -Seconds 10
    } while ($elapsed.Elapsed -lt $Timeout)
    throw 'Timed out waiting for Kudu. Check deployment history before retrying; the upload may still be running.'
}

function Invoke-AnalyticsAppService($Config, $Release, [switch] $Publish) {
    $headers = @{ Authorization = 'Bearer ' + (Get-InstallerToken $Config 'management.azure.com') }
    $resource = "/subscriptions/$($Config.Subscription)/resourceGroups/$($Config.Group)/providers/Microsoft.Web/sites/$($Config.App)"
    $arm = "https://management.azure.com$resource"
    $version = 'api-version=2024-11-01'
    $site = Invoke-InstallerRequest 'App Service lookup' "${arm}?$version" $headers
    if (![string]::Equals($site.id, $resource, [StringComparison]::OrdinalIgnoreCase) -or
        $site.properties.reserved -isnot [bool] -or $site.properties.reserved) {
        throw 'Expected the configured Windows App Service. Check the subscription, resource group and site.'
    }
    $hosts = @($site.properties.hostNameSslStates | Where-Object hostType -eq 'Repository')
    if ($hosts.Count -ne 1 -or $hosts[0].name -notmatch '\A[a-z0-9-]+\.scm\.(?:[a-z0-9-]+\.)?azurewebsites\.net\z' -or
        ($hosts[0].name -replace '\.scm\.', '.') -ne $site.properties.defaultHostName) {
        throw 'No unique public-cloud SCM host on this site. Check the target; slots and isolated environments are unsupported.'
    }
    $scm = [uri]"https://$($hosts[0].name)"
    $jobs = Invoke-InstallerRequest 'Kudu access' "$($scm.AbsoluteUri)api/continuouswebjobs" $headers
    foreach ($name in 'Office365ActivityImporter','AppInsightsImporter') {
        $match = @($jobs | Where-Object name -eq $name)
        if ($match.Count -ne 1) { throw "Expected existing $name on this site. Check the target App Service." }
        # Kudu's summary can say Stopped while another instance is running.
        $detail = $match[0].PSObject.Properties['detailed_status']
        $workers = @(if ($detail -and $detail.Value -is [string]) {
            $detail.Value -split '\r?\n' | Where-Object { $_.Trim() }
        })
        $stopped = $match[0].status -eq 'Stopped' -and $workers.Count -gt 0 -and
            !($workers -notmatch '^\S+ - Stopped\s*$')
        Write-Host "  $name : $($match[0].status) (all reported workers confirmed stopped: $stopped)"
        if ($Publish -and !$stopped) {
            throw "Wait for $name to stop before publishing. Check WEBJOBS_STOPPED=1 and Kudu status on every instance."
        }
    }
    Write-Host '  App Service and Kudu are accessible. This does not test runtime permissions.'
    if (!$Publish) { return }

    if ($site.properties.state -ne 'Running') { throw 'Kudu publishing requires a running site with WebJobs paused.' }
    $settings = Invoke-InstallerRequest 'Read WebJobs pause state' "$arm/config/appsettings/list?$version" $headers Post
    $paused = $settings.properties.PSObject.Properties['WEBJOBS_STOPPED']
    if (!$paused -or $paused.Value -ne '1') { throw 'Set WEBJOBS_STOPPED=1 and wait for both importers to stop before publishing.' }
    $settings = $null
    Write-Host '  Publishing one ZIP containing the website and both continuous WebJobs ...'
    $deployer = 'AnalyticsInsights-' + [guid]::NewGuid().ToString('N')
    $response = Invoke-InstallerRequest 'Kudu upload' "$($scm.AbsoluteUri)api/zipdeploy?isAsync=true&deployer=$deployer" $headers Post $Release.Package
    Wait-AnalyticsDeployment $scm ([string]$response.Headers['Location']) $headers -Deployer $deployer
    Write-Host '  Kudu confirmed deployment. Restarting App Service ...'
    $null = Invoke-InstallerRequest 'App Service restart' "$arm/restart?softRestart=false&synchronous=true&$version" $headers Post
    Write-Host '  Check portal health, then restore the previous WebJobs setting and verify both importers.'
}
