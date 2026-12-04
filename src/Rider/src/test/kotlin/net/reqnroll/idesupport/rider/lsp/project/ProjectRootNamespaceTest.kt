package net.reqnroll.idesupport.rider.lsp.project

import com.jetbrains.rider.model.GetProjectPropertyResult
import kotlin.test.Test
import kotlin.test.assertEquals

class ProjectRootNamespaceTest {
    private fun result(name: String, value: String) = GetProjectPropertyResult(name, value)

    @Test
    fun `fromEvaluatedProperties returns the RootNamespace value`() {
        val results = listOf(result("RootNamespace", "Contoso.Shop.Specifications"))

        assertEquals("Contoso.Shop.Specifications", ProjectRootNamespace.fromEvaluatedProperties(results))
    }

    @Test
    fun `fromEvaluatedProperties trims the value`() {
        val results = listOf(result("RootNamespace", "  My_App.Specs \t"))

        assertEquals("My_App.Specs", ProjectRootNamespace.fromEvaluatedProperties(results))
    }

    @Test
    fun `fromEvaluatedProperties returns empty for a blank value so the server falls back to the project name`() {
        assertEquals("", ProjectRootNamespace.fromEvaluatedProperties(listOf(result("RootNamespace", ""))))
        assertEquals("", ProjectRootNamespace.fromEvaluatedProperties(listOf(result("RootNamespace", "   "))))
    }

    @Test
    fun `fromEvaluatedProperties returns empty when the property is missing from the answer`() {
        assertEquals("", ProjectRootNamespace.fromEvaluatedProperties(emptyList()))
        assertEquals("", ProjectRootNamespace.fromEvaluatedProperties(listOf(result("AssemblyName", "App"))))
    }

    @Test
    fun `fromEvaluatedProperties matches the property name case-insensitively, like MSBuild`() {
        val results = listOf(result("AssemblyName", "App"), result("rootnamespace", "Contoso.App"))

        assertEquals("Contoso.App", ProjectRootNamespace.fromEvaluatedProperties(results))
    }
}
