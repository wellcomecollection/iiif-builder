namespace Wellcome.Dds.Common
{
    /// <summary>
    /// See <see cref="DdsOptions.IdentifiersApiMode"/>. A third mode, in which the registry's answer
    /// is the one stored, is planned (docs/identifiers-api-and-dds-identity.md, step 3) and not built.
    /// </summary>
    public enum IdentifiersApiMode
    {
        Off,
        Shadow
    }
}
