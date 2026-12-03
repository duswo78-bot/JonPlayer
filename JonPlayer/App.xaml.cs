using System;
using System.IO;
namespace JonPlayer {
    public partial class App : System.Windows.Application {
        protected override void OnStartup(System.Windows.StartupEventArgs e) {
            try { base.OnStartup(e); } 
            catch (Exception ex) { 
                string msg = ex.ToString(); 
                while(ex.InnerException != null) { ex = ex.InnerException; msg += "--- INNER ---" + ex.ToString(); }
                try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.txt"), msg); } catch { }
                Environment.Exit(1);
            }
        }
    }
}
