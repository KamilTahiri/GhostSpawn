# Test fixture: opens a real Core Audio session by looping a SILENT WAV (all-zero samples) for $Seconds.
# Nothing is audible, but the process shows up in the volume mixer like any app playing sound.
param([int]$Seconds = 6)
$wav = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-silence-$PID.wav"
$rate = 44100; $samples = $rate  # 1 s, 16-bit mono
$ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter($ms)
$w.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $w.Write([int](36 + $samples * 2)); $w.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
$w.Write([int]16); $w.Write([int16]1); $w.Write([int16]1); $w.Write([int]$rate); $w.Write([int]($rate * 2)); $w.Write([int16]2); $w.Write([int16]16)
$w.Write([Text.Encoding]::ASCII.GetBytes('data')); $w.Write([int]($samples * 2)); $w.Write((New-Object byte[] ($samples * 2)))
[IO.File]::WriteAllBytes($wav, $ms.ToArray())
$player = New-Object Media.SoundPlayer $wav
$player.PlayLooping()
"playing silence as pid $PID"
Start-Sleep -Seconds $Seconds
$player.Stop()
Remove-Item $wav -ErrorAction SilentlyContinue
