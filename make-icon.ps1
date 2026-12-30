# Draws app.ico (only needed again if the icon changes).
Add-Type -AssemblyName System.Drawing
$pngs = foreach ($s in 16,20,24,32,48,64,256) {
  $b = New-Object Drawing.Bitmap $s,$s; $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $g.ScaleTransform($s/64,$s/64)
  $p = New-Object Drawing.Drawing2D.GraphicsPath
  $p.AddArc(2,2,28,28,180,90); $p.AddArc(34,2,28,28,270,90); $p.AddArc(34,34,28,28,0,90); $p.AddArc(2,34,28,28,90,90); $p.CloseFigure()
  $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(11,115,88))), $p)
  $w = New-Object Drawing.Pen ([Drawing.Color]::White), 6; $w.StartCap = $w.EndCap = 'Round'; $w.LineJoin = 'Round'
  $g.DrawLine($w,32,41,32,16); $g.DrawLines($w,[Drawing.PointF[]]@((New-Object Drawing.PointF 21,27),(New-Object Drawing.PointF 32,16),(New-Object Drawing.PointF 43,27))); $g.DrawLine($w,19,50,45,50)
  $m = New-Object IO.MemoryStream; $b.Save($m,'Png'); ,@($s,$m.ToArray())
}
$o = New-Object IO.BinaryWriter ([IO.File]::Create("$PSScriptRoot\app.ico"))
$o.Write([uint16]0); $o.Write([uint16]1); $o.Write([uint16]$pngs.Count); $at = 6 + 16*$pngs.Count
foreach ($p in $pngs) { $d = $p[0] -band 255; $o.Write([byte]$d); $o.Write([byte]$d); $o.Write([uint16]0); $o.Write([uint16]1); $o.Write([uint16]32); $o.Write([uint32]$p[1].Length); $o.Write([uint32]$at); $at += $p[1].Length }
foreach ($p in $pngs) { $o.Write([byte[]]$p[1]) }
$o.Close()
