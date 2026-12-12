using Specman.Core;
using Xunit;

namespace Specman.Tests;

public class DiscoveryAndRunnerTests
{
    private static void WriteTestProject(string root)
    {
        var dir = Path.Combine(root, "Sample.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Sample.Tests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.12.0" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "RegistrationTests.cs"), """
            using Specman.Testing;

            namespace Sample.Tests;

            public class RegistrationTests
            {
                [SpecificationTest("USR-001-A")]
                public void ValidRegistrationCreatesUser() { }

                [SpecificationTest("USR-001-B", "USR-002")]
                public void AccountCanBeRetrieved() { }
            }

            [SpecificationTest("AUTH-001")]
            public class AuthTests
            {
                public void LoginWorks() { }
                public void LogoutWorks() { }
            }

            // Not a test association: different attribute name must be ignored.
            public class OtherTests
            {
                [ObsoleteSpecificationTest("USR-999")]
                public void Ignored() { }
            }
            """);
    }

    [Fact]
    public void Discovery_FindsTestProjectsAndAssociations()
    {
        using var tmp = new TempWorkspace();
        WriteTestProject(tmp.Root);

        var projects = TestProjectDiscovery.Discover(tmp.Root);
        Assert.Single(projects);
        Assert.EndsWith("Sample.Tests.csproj", projects[0]);

        var associations = AssociationDiscovery.Scan(tmp.Root);
        Assert.Contains(associations, a => a.TargetId == "USR-001-A" && a.TestName.EndsWith("ValidRegistrationCreatesUser"));
        Assert.Contains(associations, a => a.TargetId == "USR-001-B" && a.TestName.EndsWith("AccountCanBeRetrieved"));
        Assert.Contains(associations, a => a.TargetId == "USR-002" && a.TestName.EndsWith("AccountCanBeRetrieved"));
        // Class-level attribute applies to every method in the class.
        Assert.Contains(associations, a => a.TargetId == "AUTH-001" && a.TestName.EndsWith("LoginWorks"));
        Assert.Contains(associations, a => a.TargetId == "AUTH-001" && a.TestName.EndsWith("LogoutWorks"));
        Assert.DoesNotContain(associations, a => a.TargetId == "USR-999");
    }

    [Fact]
    public void TrxParser_ReadsOutcomesMessagesAndDurations()
    {
        using var tmp = new TempWorkspace();
        var trx = Path.Combine(tmp.Root, "result.trx");
        File.WriteAllText(trx, """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <TestDefinitions>
                <UnitTest name="Passes" id="11111111-1111-1111-1111-111111111111">
                  <Execution id="aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa" />
                  <TestMethod className="Sample.Tests.RegistrationTests" name="Passes" />
                </UnitTest>
                <UnitTest name="Fails" id="22222222-2222-2222-2222-222222222222">
                  <Execution id="bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" />
                  <TestMethod className="Sample.Tests.RegistrationTests" name="Fails" />
                </UnitTest>
              </TestDefinitions>
              <Results>
                <UnitTestResult executionId="aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa" testName="Passes" outcome="Passed" duration="00:00:01.5000000" />
                <UnitTestResult executionId="bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" testName="Fails" outcome="Failed" duration="00:00:00.2500000">
                  <Output><ErrorInfo><Message>Expected true but was false</Message><StackTrace>at Sample.Tests.RegistrationTests.Fails()</StackTrace></ErrorInfo></Output>
                </UnitTestResult>
              </Results>
            </TestRun>
            """);

        var results = TestRunner.ParseTrx(trx);
        Assert.Equal(2, results.Count);
        var pass = results.Single(r => r.TestName.EndsWith("Passes"));
        Assert.Equal("passed", pass.Outcome);
        Assert.Equal(1.5, pass.DurationSeconds, precision: 3);
        var fail = results.Single(r => r.TestName.EndsWith("Fails"));
        Assert.Equal("failed", fail.Outcome);
        Assert.Contains("Expected true", fail.ErrorMessage);
    }
}
