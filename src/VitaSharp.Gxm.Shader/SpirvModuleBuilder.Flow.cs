namespace VitaSharp.Core.Gxm.Shader;

/// <summary>What conditions and control flow add to the module.</summary>
internal sealed partial class SpirvModuleBuilder
{
    public uint BoolConstant(bool value) => Declare(new Declaration(value ? SpirvOp.ConstantTrue : SpirvOp.ConstantFalse, Type('b', 1)));

    /// <summary>Goes on in the block <paramref name="label"/>.</summary>
    public void StartBlock(uint label) => EmitStatement(SpirvOp.Label, label);
}
