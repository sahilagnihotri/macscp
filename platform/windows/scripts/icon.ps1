# Draws the app icon: two panes in the two side colours, with an arrow each way.
param([string]$Out)
Add-Type -AssemblyName System.Drawing
function Draw($n) {
  $b = [Drawing.Bitmap]::new($n, $n); $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $s = $n / 32.0
  function Panel($x, $c, $left) { $p = [Drawing.Drawing2D.GraphicsPath]::new(); $r = 5*$s; $w = 13.5*$s; $h = 26*$s; $y = 3*$s; $x *= $s
    if ($left) { $p.AddArc($x,$y,2*$r,2*$r,180,90); $p.AddLine($x+$w,$y,$x+$w,$y+$h); $p.AddArc($x,$y+$h-2*$r,2*$r,2*$r,90,90) }
    else { $p.AddArc($x+$w-2*$r,$y,2*$r,2*$r,270,90); $p.AddArc($x+$w-2*$r,$y+$h-2*$r,2*$r,2*$r,0,90); $p.AddLine($x,$y+$h,$x,$y) }
    $p.CloseFigure(); $g.FillPath([Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($c)), $p) }
  Panel 2 '#2F5D8C' $true; Panel 16.5 '#0B7A6B' $false
  $w = [Drawing.SolidBrush]::new([Drawing.Color]::White)
  function Poly($pts) { $g.FillPolygon($w, [Drawing.PointF[]]($pts | % { [Drawing.PointF]::new($_[0]*$s, $_[1]*$s) })) }
  Poly @(@(6,10.6),@(19,10.6),@(19,7.2),@(26,12.2),@(19,17.2),@(19,13.8),@(6,13.8))
  Poly @(@(26,18.2),@(13,18.2),@(13,14.8+0.6),@(6,19.8),@(13,24.8),@(13,21.4),@(26,21.4))
  $g.Dispose(); $m = [IO.MemoryStream]::new(); $b.Save($m, 'Png'); ,$m.ToArray() }
$sizes = 16,20,24,32,40,48,64,128,256; $images = $sizes | % { ,(Draw $_) }
$o = [IO.BinaryWriter]::new([IO.File]::Create($Out)); $o.Write([uint16]0); $o.Write([uint16]1); $o.Write([uint16]$sizes.Count); $at = 6 + 16*$sizes.Count
for ($i=0; $i -lt $sizes.Count; $i++) { $n = $sizes[$i] % 256; $o.Write([byte]$n); $o.Write([byte]$n); $o.Write([uint16]0); $o.Write([uint16]1); $o.Write([uint16]32); $o.Write([uint32]$images[$i].Length); $o.Write([uint32]$at); $at += $images[$i].Length }
$images | % { $o.Write([byte[]]$_) }; $o.Close()
