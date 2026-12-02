namespace Clc.Sip
{
    public enum SipChecksumStatus
    {
        NotChecked,
        Valid,
        Invalid,
        Missing
    }

    public class SipTransaction
    {
        public string Message { get; set; }
        public string Response { get; set; }
        public SipChecksumStatus ChecksumStatus { get; set; }
        public bool ChecksumValid => !ConnectionReset && ChecksumStatus is SipChecksumStatus.NotChecked or SipChecksumStatus.Valid;
        public string TransportError { get; set; }
        public long ResponseTime { get; set; }
        public bool ConnectionReset { get; set; }
        public override string ToString()
        {
            return string.Format("--> {0} \r\n<-- {1}\r\n", Message, Response);
        }
    }
}
