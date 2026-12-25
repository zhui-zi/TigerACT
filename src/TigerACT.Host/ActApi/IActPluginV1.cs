using System.Windows.Forms;

namespace TigerACT.Host.ActApi;

public interface IActPluginV1
{
    void InitPlugin(TabPage pluginScreenSpace, Label pluginStatusText);

    void DeInitPlugin();
}
