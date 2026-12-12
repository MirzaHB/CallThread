using System.Windows.Forms;

namespace Desktop;

public sealed class MainForm : Form
{
    public MainForm() => Text = Core.Greeter.Hello("desktop");
}
