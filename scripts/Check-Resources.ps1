$ErrorActionPreference='Stop'
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
[xml]$doc=Get-Content -LiteralPath (Join-Path $root 'src\WinAutoTask.Core\English.resx') -Raw -Encoding utf8
$map=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($row in $doc.root.data){
    $key=$row.GetAttribute('name')
    $value=$row.SelectSingleNode('value').InnerText
    if(!$value.Trim()){throw "Empty translation for $key"}
    $map.Add($key,$value)
    foreach($i in 0..9){
        if($key.Contains('{'+$i) -ne $value.Contains('{'+$i)){throw "Format argument mismatch for $key"}
    }
}
$missing=New-Object Collections.Generic.List[string]
foreach($file in Get-ChildItem (Join-Path $root 'src') -File -Recurse -Include *.cs,*.xaml | Where-Object FullName -NotMatch '\\(bin|obj)\\'){
    $body=[IO.File]::ReadAllText($file.FullName)
    foreach($m in [regex]::Matches($body,'\bT\(\s*"((?:[^"\\]|\\.)*)"|\{\w+:T\s+''([^'']+)''\}')){
        $key=if($m.Groups[1].Success){[regex]::Unescape($m.Groups[1].Value)}else{[Net.WebUtility]::HtmlDecode($m.Groups[2].Value)}
        if($key -match '[\uAC00-\uD7A3]' -and !$map.ContainsKey($key)){$missing.Add($key)}
    }
}
if($missing.Count){throw ('Missing English resources: '+($missing -join ', '))}
Write-Output "Verified $($map.Count) translations."
