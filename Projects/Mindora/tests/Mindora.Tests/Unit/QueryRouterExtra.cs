using Mindora.Core.Retrieval;

namespace Mindora.Tests.Unit;

public class QueryRouterKnownEntityTests
{
    [Fact]
    public void General_question_about_a_personal_project_name_is_retrieved_not_skipped()
    {
        Assert.Equal(RetrievalStrategy.NoRetrieval, QueryRouter.Route("What is a vector database?", _ => false).Strategy);
        Assert.Equal(RetrievalStrategy.Hybrid, QueryRouter.Route("What is the Mindora receiver port?", q => q.Contains("Mindora")).Strategy);
    }
}
