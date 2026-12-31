using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    // Only the web page paints the test colours. A blank WebView or a captured host window cannot pass.
    private const string Page = """
        <!doctype html>
        <style>
          body { margin: 0 }
          canvas { display: block; width: 100vw; height: 100vh }
        </style>
        <canvas width="600" height="300"></canvas>
        <script>
          const ctx = document.querySelector('canvas').getContext('2d');
          ['#16856B', '#F6AC37', '#6149CF'].forEach((colour, i) => {
            ctx.fillStyle = colour;
            ctx.fillRect(i * 200, 0, 200, 300);
          });
          window.chrome.webview.postMessage('painted');
        </script>
        """;

    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var form = new Form { ClientSize = new Size(600, 300), FormBorderStyle = FormBorderStyle.None };
        using var view = new WebView2 { Dock = DockStyle.Fill, CreationProperties = new() { UserDataFolder = args[0] } };
        form.Controls.Add(view);
        form.Shown += async (_, _) =>
        {
            try
            {
                await view.EnsureCoreWebView2Async();
                view.WebMessageReceived += (_, e) =>
                {
                    if (e.TryGetWebMessageAsString() == "painted")
                        File.WriteAllText(args[1], view.CoreWebView2.BrowserProcessId.ToString());
                };
                view.NavigateToString(Page);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Environment.ExitCode = 1;
                form.Close();
            }
        };
        Application.Run(form);
    }
}
