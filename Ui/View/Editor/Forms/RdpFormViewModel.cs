using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using Newtonsoft.Json;

namespace _1RM.View.Editor.Forms
{
    public class RdpFormViewModel : ProtocolBaseWithAddressPortUserPwdFormViewModel
    {
        public new RDP New { get; }
        public RdpFormViewModel(RDP protocolBase) : base(protocolBase)
        {
            New = protocolBase;
        }

        public override bool CanSave()
        {
            if (New.UseCloudflareTunnel == true && !string.IsNullOrEmpty(New[nameof(New.CloudflareHostname)]))
                return false;
            return base.CanSave();
        }
    }
}
