"""用仓库里的客户端账号库验收互通。只在临时目录内编译，不启动桌面程序。"""
import json
from pathlib import Path
import subprocess
from urllib.parse import urlsplit

from account_server import ROOT

CODE = r'''
using FastTranslation.Core.Account;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

var host = new Uri(Console.ReadLine()!);
if (!host.IsLoopback) return 1;
using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
var api = new AccountApiClient(http, host.AbsoluteUri);
var email = Console.ReadLine()!;
var password = Console.ReadLine()!;
var fingerprint = Console.ReadLine()!;
var source = Console.ReadLine()!;
var result = await api.LoginAsync(email, password, fingerprint, "Fast Translation · Windows", default);
if (!result.Succeeded) return 2;
var session = result.Value!.Session;
if (source.Length != 0)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, "/v1/chat/completions"));
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
    request.Headers.Add(AccountApiClient.DeviceHeaderName, fingerprint);
    request.Headers.Add("X-FT-Request-Id", Guid.NewGuid().ToString());
    request.Content = JsonContent.Create(new { model = "qwen-mt-flash", messages = new[] { new { role = "user", content = source } } });
    using var response = await http.SendAsync(request);
    if (!response.IsSuccessStatusCode) return 3;
}
var usage = await api.GetUsageAsync(session.AccessToken, default, fingerprint);
if (!usage.Succeeded) return 4;
var signedOut = await api.LogoutAsync(session.AccessToken, default);
if (!signedOut.Succeeded) return 5;
Console.WriteLine(JsonSerializer.Serialize(new {
    id = session.Profile.Id, used = usage.Value!.UsedMonthlyChars, daily = usage.Value.UsedDailyChars,
    name = session.Profile.DisplayName, available = usage.Value.RemainingMonthlyChars,
}));
return 0;
'''


def build(temp):
    work = Path(temp) / 'desktop'
    work.mkdir()
    library = ROOT / 'src/FastTranslation.Core/FastTranslation.Core.csproj'
    project = work / 'Probe.csproj'
    project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
        <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
        <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
        <ItemGroup><ProjectReference Include="{library}" /></ItemGroup>
    </Project>""", encoding='utf-8')
    (work / 'Program.cs').write_text(CODE,encoding='utf-8')
    subprocess.run(['dotnet','build',str(project),'-c','Release','--artifacts-path',str(work / 'artifacts'),
                    '-p:NuGetAudit=false','--nologo','--verbosity','quiet'], cwd=work,check=True,timeout=120)
    return next((work / 'artifacts/bin/Probe').rglob('Probe.dll'))


def verify(probe, url, email, password, fingerprint, source=''):
    if urlsplit(url).hostname != '127.0.0.1':
        raise ValueError('仅限本机验收')
    values = '\n'.join([url,email,password,fingerprint,source,''])
    result = subprocess.run(['dotnet',str(probe)],input=values,text=True,encoding='utf-8',capture_output=True,
                            check=True,timeout=25)
    return json.loads(result.stdout)
