using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class GenericSharedCallResolutionTests
{
    private ApplicationAnalysisContext _app = null!;
    private MethodAnalysisContext _getComponent = null!;
    private MethodAnalysisContext _compareExchange = null!;
    private TypeAnalysisContext _transform = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        _app = TestGameLoader.LoadSimple2019Game();
        var coreModule = _app.GetAssemblyByName("UnityEngine.CoreModule")!;
        _getComponent = coreModule
            .GetTypeByFullName("UnityEngine.Component")!
            .Methods.Single(method => method.Name == "GetComponent"
                                      && method.GenericParameters.Count == 1
                                      && method.Parameters.Count == 0);
        _transform = coreModule.GetTypeByFullName("UnityEngine.Transform")!;
        _compareExchange = _app.GetAssemblyByName("mscorlib")!
            .GetTypeByFullName("System.Threading.Interlocked")!
            .Methods.Single(method => method.Name == "CompareExchange" && method.GenericParameters.Count == 1);
    }

    [Test]
    public void SameGenericDefinitionAndUniqueReturnTypeResolves()
    {
        var objectVariant = _getComponent.MakeGenericInstanceMethod(_app.SystemTypes.SystemObjectType);
        var transformVariant = _getComponent.MakeGenericInstanceMethod(_transform);
        var result = new LocalVariable("result", new Register(null, "X0"), _transform);
        var call = new Instruction(0, OpCode.Call, new Immediate(0x1234), result);

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(
            call,
            [objectVariant, transformVariant]);

        Assert.That(resolved, Is.SameAs(transformVariant));
    }

    [Test]
    public void OpenDefinitionAndObjectRepresentativeInstantiateExactResultType()
    {
        var objectVariant = _getComponent.MakeGenericInstanceMethod(_app.SystemTypes.SystemObjectType);
        var result = new LocalVariable("result", new Register(null, "X0"), _transform);
        var call = new Instruction(0, OpCode.Call, new Immediate(0x1234), result);

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(
            call,
            [_getComponent, objectVariant]);

        Assert.That(resolved, Is.TypeOf<ConcreteGenericMethodAnalysisContext>());
        var concrete = (ConcreteGenericMethodAnalysisContext)resolved!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(concrete.BaseMethodContext, Is.SameAs(_getComponent));
            Assert.That(concrete.MethodGenericParameters, Is.EqualTo(new[] { _transform }));
            Assert.That(concrete.ReturnType, Is.SameAs(_transform));
        }
    }

    [Test]
    public void DifferentGenericDefinitionsAreRejectedEvenWithUniqueReturnType()
    {
        var getComponent = _getComponent.MakeGenericInstanceMethod(_transform);
        var compareExchange = _compareExchange.MakeGenericInstanceMethod(_app.SystemTypes.SystemObjectType);
        var result = new LocalVariable("result", new Register(null, "X0"), _transform);
        var call = new Instruction(0, OpCode.Call, new Immediate(0x1234), result);

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(
            call,
            [getComponent, compareExchange]);

        Assert.That(resolved, Is.Null);
    }

    [Test]
    public void DuplicateReturnTypeIsRejected()
    {
        var first = _getComponent.MakeGenericInstanceMethod(_transform);
        var second = _getComponent.MakeGenericInstanceMethod(_transform);
        var result = new LocalVariable("result", new Register(null, "X0"), _transform);
        var call = new Instruction(0, OpCode.Call, new Immediate(0x1234), result);

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(call, [first, second]);

        Assert.That(resolved, Is.Null);
    }

    [Test]
    public void UntypedDestinationIsRejected()
    {
        var objectVariant = _getComponent.MakeGenericInstanceMethod(_app.SystemTypes.SystemObjectType);
        var transformVariant = _getComponent.MakeGenericInstanceMethod(_transform);
        var call = new Instruction(
            0,
            OpCode.Call,
            new Immediate(0x1234),
            new LocalVariable("result", new Register(null, "X0")));

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(
            call,
            [objectVariant, transformVariant]);

        Assert.That(resolved, Is.Null);
    }

    [Test]
    public void SameGenericShapeOnAnotherMethodIsRejected()
    {
        var objectVariant = _compareExchange.MakeGenericInstanceMethod(_app.SystemTypes.SystemObjectType);
        var result = new LocalVariable("result", new Register(null, "X0"), _app.SystemTypes.SystemStringType);
        var call = new Instruction(0, OpCode.Call, new Immediate(0x1234), result);

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(
            call,
            [_compareExchange, objectVariant]);

        Assert.That(resolved, Is.Null);
    }

    [Test]
    public void NonComponentDestinationIsRejected()
    {
        var objectVariant = _getComponent.MakeGenericInstanceMethod(_app.SystemTypes.SystemObjectType);
        var result = new LocalVariable("result", new Register(null, "X0"), _app.SystemTypes.SystemStringType);
        var call = new Instruction(0, OpCode.Call, new Immediate(0x1234), result);

        var resolved = MetadataResolver.TryResolveComponentGetComponentByReturnType(
            call,
            [_getComponent, objectVariant]);

        Assert.That(resolved, Is.Null);
    }
}
