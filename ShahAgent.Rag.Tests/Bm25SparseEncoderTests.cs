using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class Bm25SparseEncoderTests
{
    private readonly Bm25SparseEncoder _encoder = new();

    [Fact]
    public void Tokenize_SplitsOnNonAlphanumericAndLowercases()
    {
        var tokens = Bm25SparseEncoder.Tokenize("Order #A-123, shipped! Price: 49.90 AZN");

        Assert.Equal(["order", "123", "shipped", "price", "49", "90", "azn"], tokens);
    }

    [Fact]
    public void Tokenize_HandlesTurkishAndAzerbaijaniLetters()
    {
        var tokens = Bm25SparseEncoder.Tokenize("Şəhər İstanbul ÇOX gözəl");

        Assert.Equal(4, tokens.Count);
        Assert.Equal("şəhər", tokens[0]);
        Assert.EndsWith("stanbul", tokens[1], StringComparison.Ordinal);
        Assert.Equal("çox", tokens[2]);
        Assert.Equal("gözəl", tokens[3]);
        // Case folding is consistent between query and document side, whatever the runtime maps İ to.
        Assert.Equal(Bm25SparseEncoder.Tokenize("İSTANBUL")[0], Bm25SparseEncoder.Tokenize("İstanbul")[0]);
    }

    [Fact]
    public void Tokenize_DropsSingleCharacterTokens()
    {
        var tokens = Bm25SparseEncoder.Tokenize("a b cd e");

        Assert.Equal(["cd"], tokens);
    }

    [Fact]
    public void HashToken_IsStableAndDistinct()
    {
        Assert.Equal(Bm25SparseEncoder.HashToken("refund"), Bm25SparseEncoder.HashToken("refund"));
        Assert.NotEqual(Bm25SparseEncoder.HashToken("refund"), Bm25SparseEncoder.HashToken("refunds"));
        Assert.Equal(2166136261u ^ 0 ^ 0, Bm25SparseEncoder.HashToken(string.Empty));
    }

    [Fact]
    public void EncodeDocument_EmptyText_ReturnsEmptyVector()
    {
        var vector = _encoder.EncodeDocument("   ");

        Assert.True(vector.IsEmpty);
    }

    [Fact]
    public void EncodeDocument_IndicesAreSortedAndUnique()
    {
        var vector = _encoder.EncodeDocument("the refund the policy the window refund");

        Assert.Equal(vector.Indices.Length, vector.Values.Length);
        Assert.Equal(vector.Indices.Distinct().Count(), vector.Indices.Length);
        Assert.Equal(vector.Indices.OrderBy(index => index), vector.Indices);
    }

    [Fact]
    public void EncodeDocument_RepeatedTermsSaturate()
    {
        var once = _encoder.EncodeDocument("refund");
        var thrice = _encoder.EncodeDocument("refund refund refund");
        var many = _encoder.EncodeDocument(string.Join(' ', Enumerable.Repeat("refund", 50)));

        var onceWeight = once.Values[0];
        var thriceWeight = thrice.Values[0];
        var manyWeight = many.Values[0];

        Assert.True(thriceWeight > onceWeight);
        Assert.True(manyWeight > thriceWeight);
        // BM25 upper bound is k1 + 1.
        Assert.True(manyWeight < Bm25SparseEncoder.DefaultK1 + 1f);
        Assert.True(manyWeight - thriceWeight < thriceWeight - onceWeight, "gains must diminish");
    }

    [Fact]
    public void EncodeDocument_LongerDocumentsGetLowerTermWeights()
    {
        var shortDoc = _encoder.EncodeDocument("refund policy");
        var longDoc = _encoder.EncodeDocument("refund policy " + string.Join(' ', Enumerable.Range(0, 400).Select(i => $"filler{i}")));

        var refund = Bm25SparseEncoder.HashToken("refund");
        var shortWeight = shortDoc.Values[Array.IndexOf(shortDoc.Indices, refund)];
        var longWeight = longDoc.Values[Array.IndexOf(longDoc.Indices, refund)];

        Assert.True(shortWeight > longWeight);
    }

    [Fact]
    public void EncodeQuery_DistinctTermsWeighOne_RepeatsIgnored()
    {
        var vector = _encoder.EncodeQuery("refund refund window");

        Assert.Equal(2, vector.Indices.Length);
        Assert.All(vector.Values, value => Assert.Equal(1f, value));
    }

    [Fact]
    public void EncodeQuery_BoostTermsGetHigherWeight()
    {
        var vector = _encoder.EncodeQuery("what is the refund window", boostTerms: ["SKU-778"], boostWeight: 3f);

        var sku = Array.IndexOf(vector.Indices, Bm25SparseEncoder.HashToken("sku"));
        var code = Array.IndexOf(vector.Indices, Bm25SparseEncoder.HashToken("778"));
        var refund = Array.IndexOf(vector.Indices, Bm25SparseEncoder.HashToken("refund"));

        Assert.Equal(3f, vector.Values[sku]);
        Assert.Equal(3f, vector.Values[code]);
        Assert.Equal(1f, vector.Values[refund]);
    }

    [Fact]
    public void QueryAndDocument_ShareIndicesForTheSameTerm()
    {
        var document = _encoder.EncodeDocument("Our refund window is 14 days.");
        var query = _encoder.EncodeQuery("refund window?");

        Assert.All(query.Indices, index => Assert.Contains(index, document.Indices));
    }

    [Theory]
    [InlineData("qiymət nə qədərdir?", "Qiymətlərimiz aşağıdakılardır.")] // AZ: price vs our prices
    [InlineData("çatdırılma", "Çatdırılmanın müddəti 3 gündür.")] // AZ: delivery vs of the delivery
    [InlineData("müştəri", "Müştərilərimizdən rəy alırıq.")] // AZ: customer vs from our customers
    [InlineData("sipariş", "Siparişlerinizden memnun kalmazsanız iade edin.")] // TR: order vs from your orders
    [InlineData("fatura", "Faturada vergi numarası yazılıdır.")] // TR: invoice vs on the invoice
    public void InflectedAzerbaijaniAndTurkishForms_ShareAKeywordTerm(string query, string document)
    {
        Assert.True(SharedTerms(query, document) > 0);
    }

    [Theory]
    [InlineData("sirket", "Şirkətimiz 2010-cu ildə qurulub.")]
    [InlineData("qiymet", "Qiymət siyahısı")]
    [InlineData("musteri xidmeti", "Müştəri xidməti 24/7 işləyir.")]
    public void QueryTypedWithoutDiacritics_MatchesDocumentWithThem(string query, string document)
    {
        Assert.True(SharedTerms(query, document) > 0);
    }

    [Fact]
    public void ExactWordForm_ScoresHigherThanAnInflectedForm()
    {
        var query = _encoder.EncodeQuery("qiymətlər");

        var exact = Dot(query, _encoder.EncodeDocument("qiymətlər"));
        var inflected = Dot(query, _encoder.EncodeDocument("qiymət"));

        Assert.True(inflected > 0);
        Assert.True(exact > inflected);
    }

    [Theory]
    [InlineData("code")]
    [InlineData("menu")]
    [InlineData("refund")]
    [InlineData("sku")]
    [InlineData("2024")]
    public void ShortOrUninflectedWords_KeepOnlyTheirExactTerm(string word)
    {
        var vector = _encoder.EncodeQuery(word);

        Assert.Equal([Bm25SparseEncoder.HashToken(word)], vector.Indices);
    }

    [Theory]
    [InlineData("qiymətlərimizdən", "qiymet")]
    [InlineData("pulsuzdur", "pulsuz")]
    [InlineData("siparişlerinizden", "siparis")]
    [InlineData("evlər", "evler")] // stem would be shorter than three letters, so the plural stays
    public void ExpandTerms_StemsCommonInflectionEndings(string token, string expectedStem)
    {
        Assert.Equal(expectedStem, KnowledgeTermNormalizer.ExpandTerms(token)[^1]);
    }

    [Theory]
    [InlineData("kassa", "kassaya", "kassanı", "kassada", "kassadan")]
    [InlineData("çatdırılma", "çatdırılmanın", "çatdırılmada", "çatdırılması")]
    public void ExpandTerms_AllFormsOfAVowelEndingWord_ShareOneStem(params string[] forms)
    {
        // Stems are matching keys, not dictionary words: a vowel-ending root may lose its last vowel, but every form does.
        var stems = forms.Select(form => KnowledgeTermNormalizer.ExpandTerms(form)[^1]).Distinct().ToList();

        Assert.Single(stems);
    }

    [Fact]
    public void DocumentLengthNormalisation_CountsWordsNotExpandedTerms()
    {
        // "qiymətlər" expands to three terms; its weight must match a plain word in an equally long passage.
        var azerbaijani = _encoder.EncodeDocument("qiymətlər");
        var english = _encoder.EncodeDocument("prices");

        Assert.Equal(english.Values[0], azerbaijani.Values[Array.IndexOf(azerbaijani.Indices, Bm25SparseEncoder.HashToken("qiymətlər"))]);
    }

    private int SharedTerms(string query, string document)
        => _encoder.EncodeQuery(query).Indices.Intersect(_encoder.EncodeDocument(document).Indices).Count();

    private static float Dot(SparseVector query, SparseVector document)
    {
        var total = 0f;
        for (var i = 0; i < query.Indices.Length; i++)
        {
            var position = Array.IndexOf(document.Indices, query.Indices[i]);
            if (position >= 0)
            {
                total += query.Values[i] * document.Values[position];
            }
        }

        return total;
    }

    [Fact]
    public void Constructor_RejectsInvalidParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25SparseEncoder(k1: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25SparseEncoder(b: 1.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25SparseEncoder(averageDocumentLength: 0));
    }
}
