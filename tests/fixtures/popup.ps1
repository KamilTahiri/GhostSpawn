# Test fixture: a solid blue (#0000FF) parent window with a modal MessageBox owned by it.
# Run it through ghostrun; the screenshot must show the dialog on top of the blue window.
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$form = New-Object Windows.Forms.Form
$form.Text = 'GhostRun parent'
$form.BackColor = [Drawing.Color]::FromArgb(0, 0, 255)
$form.Size = New-Object Drawing.Size(900, 600)
$form.StartPosition = 'CenterScreen'
$form.Add_Shown({
    $form.BeginInvoke([Action]{
        [void][Windows.Forms.MessageBox]::Show($form, 'This dialog must be on top of the blue window.', 'GhostRun popup',
            'OK', 'Error')
    }) | Out-Null
})
[Windows.Forms.Application]::Run($form)
