$ErrorActionPreference = 'Stop'
$cs = "Server=localhost;Database=SSRCS_SXC_NEW_TEST;User ID=sa;Password=1;TrustServerCertificate=True;Encrypt=False;Connect Timeout=8"
$out = Join-Path $env:TEMP 'dicts.tsv'
$conn = New-Object System.Data.SqlClient.SqlConnection $cs
$conn.Open()
$cmd = $conn.CreateCommand()
$cmd.CommandText = "SELECT Id, dict_type_id, [value] FROM dbo.sys_dict_data ORDER BY Id"
$rd = $cmd.ExecuteReader()
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("Id`tdict_type_id`tvalue")
while ($rd.Read()) {
  $id = $rd.GetValue(0); $t = $rd.GetValue(1); $v = $rd.GetValue(2)
  $vv = if ($v -is [System.DBNull]) { '' } else { ([string]$v).Replace("`t",' ').Replace("`r",' ').Replace("`n",' ') }
  [void]$sb.AppendLine("$id`t$t`t$vv")
}
$rd.Close()

$cmd2 = $conn.CreateCommand()
$cmd2.CommandText = "SELECT cell_code FROM dbo.WCS_CELL ORDER BY cell_code"
$rd2 = $cmd2.ExecuteReader()
$codes = New-Object System.Collections.Generic.List[string]
while ($rd2.Read()) { $codes.Add($rd2.GetString(0)) }
$rd2.Close()
$conn.Close()

[System.IO.File]::WriteAllText($out, $sb.ToString(), (New-Object System.Text.UTF8Encoding $false))
[System.IO.File]::WriteAllText((Join-Path $env:TEMP 'codes.txt'), ($codes -join "`n"), (New-Object System.Text.UTF8Encoding $false))
"written dicts.tsv and codes.txt, codes=" + $codes.Count
