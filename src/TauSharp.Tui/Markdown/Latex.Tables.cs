using System.Collections.Frozen;

namespace TauSharp.Tui;

internal static partial class Latex
{
    private static readonly FrozenDictionary<string, string> Symbols = Pairs("""
        alpha α beta β gamma γ delta δ epsilon ϵ varepsilon ε zeta ζ eta η theta θ vartheta ϑ iota ι kappa κ varkappa ϰ lambda λ mu μ nu ν
        xi ξ pi π varpi ϖ rho ρ varrho ϱ sigma σ varsigma ς tau τ upsilon υ phi ϕ varphi φ chi χ psi ψ omega ω Gamma Γ Delta Δ Theta Θ
        Lambda Λ Xi Ξ Pi Π Sigma Σ Upsilon Υ Phi Φ Psi Ψ Omega Ω pm ± mp ∓ times × div ÷ cdot · ast ∗ star ⋆ circ ∘ bullet • oplus ⊕
        ominus ⊖ otimes ⊗ oslash ⊘ odot ⊙ bigcirc ○ dagger † ddagger ‡ amalg ⨿ uplus ⊎ sqcap ⊓ sqcup ⊔ bowtie ⋈ Join ⋈ ltimes ⋉ rtimes ⋊
        leftouterjoin ⟕ rightouterjoin ⟖ fullouterjoin ⟗ triangleleft ◁ triangleright ▷ wr ≀ cap ∩ cup ∪ bigcap ⋂ bigcup ⋃ bigwedge ⋀
        bigvee ⋁ bigsqcup ⨆ biguplus ⨄ bigoplus ⨁ bigotimes ⨂ bigodot ⨀ setminus ∖ in ∈ notin ∉ ni ∋ subset ⊂ supset ⊃ subseteq ⊆ supseteq
        ⊇ sqsubset ⊏ sqsupset ⊐ sqsubseteq ⊑ sqsupseteq ⊒ prec ≺ preceq ≼ succ ≻ succeq ≽ ll ≪ gg ≫ le ≤ leq ≤ leqslant ≤ ge ≥ geq ≥
        geqslant ≥ ne ≠ neq ≠ equiv ≡ approx ≈ sim ∼ simeq ≃ cong ≅ asymp ≍ doteq ≐ propto ∝ parallel ∥ perp ⊥ mid ∣ vdash ⊢ dashv ⊣
        models ⊨ Vdash ⊩ Vvdash ⊪ nvdash ⊬ nvDash ⊭ forall ∀ exists ∃ nexists ∄ neg ¬ land ∧ wedge ∧ lor ∨ vee ∨ to → rightarrow →
        longrightarrow → leftarrow ← longleftarrow ← gets ← leftrightarrow ↔ longleftrightarrow ↔ hookleftarrow ↩ hookrightarrow ↪
        twoheadleftarrow ↞ twoheadrightarrow ↠ leftharpoonup ↼ leftharpoondown ↽ rightharpoonup ⇀ rightharpoondown ⇁ rightleftharpoons ⇌
        leftrightharpoons ⇋ nearrow ↗ searrow ↘ swarrow ↙ nwarrow ↖ rightsquigarrow ⇝ leadsto ⇝ Rightarrow ⇒ Longrightarrow ⇒ Leftarrow ⇐
        Longleftarrow ⇐ Leftrightarrow ⇔ Longleftrightarrow ⇔ implies ⇒ iff ⇔ mapsto ↦ longmapsto ↦ uparrow ↑ downarrow ↓ partial ∂ nabla
        ∇ int ∫ iint ∬ iiint ∭ oint ∮ sum ∑ prod ∏ coprod ∐ infty ∞ emptyset ∅ varnothing ∅ angle ∠ therefore ∴ because ∵ aleph ℵ beth ℶ
        gimel ℷ daleth ℸ top ⊤ bot ⊥ triangle △ square □ lozenge ◊ checkmark ✓ complement ∁ wp ℘ prime ′ ldots … dots … cdots ⋯ vdots ⋮
        ddots ⋱ ell ℓ hbar ℏ Im ℑ Re ℜ langle ⟨ rangle ⟩ vert | lvert | rvert | Vert ‖ lVert ‖ rVert ‖ lbrace { rbrace } backslash \
        lfloor ⌊ rfloor ⌋ lceil ⌈ rceil ⌉ colon :
        """);

    private static readonly FrozenDictionary<string, string> NegatedSymbols = Pairs("""
        < ≮ > ≯ = ≠ ∈ ∉ ∋ ∌ ∣ ∤ ∥ ∦ ∼ ≁ ≃ ≄ ≅ ≇ ≈ ≉ ≡ ≢ ≤ ≰ ≥ ≱ ≺ ⊀ ≻ ⊁ ⊂ ⊄ ⊃ ⊅ ⊆ ⊈ ⊇ ⊉ ⊢ ⊬ ⊨ ⊭ ↔ ↮ ← ↚ → ↛ ⇒ ⇏ ⇐ ⇍ ⇔ ⇎ ≼ ⋠ ≽ ⋡
        """);

    private static readonly FrozenDictionary<string, string> Blackboard = Pairs("""
        C ℂ H ℍ N ℕ P ℙ Q ℚ R ℝ Z ℤ
        """);

    private static readonly FrozenDictionary<string, string> Superscripts = Pairs("""
        0 ⁰ 1 ¹ 2 ² 3 ³ 4 ⁴ 5 ⁵ 6 ⁶ 7 ⁷ 8 ⁸ 9 ⁹ + ⁺ - ⁻ = ⁼ ( ⁽ ) ⁾ a ᵃ b ᵇ c ᶜ d ᵈ e ᵉ f ᶠ g ᵍ h ʰ i ⁱ j ʲ k ᵏ l ˡ m ᵐ n ⁿ o ᵒ p ᵖ r ʳ s
        ˢ t ᵗ u ᵘ v ᵛ w ʷ x ˣ y ʸ z ᶻ
        """);

    private static readonly FrozenDictionary<string, string> Subscripts = Pairs("""
        0 ₀ 1 ₁ 2 ₂ 3 ₃ 4 ₄ 5 ₅ 6 ₆ 7 ₇ 8 ₈ 9 ₉ + ₊ - ₋ = ₌ ( ₍ ) ₎ a ₐ e ₑ h ₕ i ᵢ j ⱼ k ₖ l ₗ m ₘ n ₙ o ₒ p ₚ r ᵣ s ₛ t ₜ u ᵤ v ᵥ x ₓ
        """);

    /// <summary>Combining characters by command, as hexadecimal code points.</summary>
    private static readonly FrozenDictionary<string, string> Accents = Pairs("""
        acute 0301 bar 0305 breve 0306 check 030c ddot 0308 dot 0307 grave 0300 hat 0302 mathring 030a overleftarrow 20d6
        overleftrightarrow 20e1 overline 0305 overrightarrow 20d7 tilde 0303 underline 0332 vec 20d7 widehat 0302 widetilde 0303
        """, value => ((char)Convert.ToInt32(value, 16)).ToString());

    private static readonly FrozenSet<string> NamedOperators = Words("""
        arccos arcsin arctan arg cos cosh cot coth csc deg det dim exp gcd hom inf ker lg lim liminf limsup ln log max min Pr sec sin sinh
        sup tan tanh
        """);

    private static readonly FrozenSet<string> LimitOperators = Words("""
        argmax argmin inf injlim lim liminf limsup max min projlim sup
        """);

    private static readonly FrozenSet<string> DisplayLimitSymbols = Words("""
        bigcap bigcup bigodot bigoplus bigotimes bigsqcup biguplus bigvee bigwedge coprod int iint iiint oint prod sum
        """);

    private static readonly FrozenSet<string> RelationCommands = Words("""
        Leftarrow Leftrightarrow Longleftarrow Longleftrightarrow Longrightarrow Rightarrow Join Vdash Vvdash approx asymp bowtie cong
        dashv fullouterjoin doteq downarrow equiv ge geq geqslant gets gg hookleftarrow hookrightarrow iff implies in leadsto le leftarrow
        leftharpoondown leftharpoonup leftrightarrow leftrightharpoons leftouterjoin leq leqslant ll longleftarrow longleftrightarrow
        longmapsto longrightarrow ltimes mapsto mid models ne nearrow neq ni notin nvdash nvDash nwarrow parallel perp prec preceq propto
        rightharpoondown rightharpoonup rightleftharpoons rightouterjoin rightarrow rightsquigarrow rtimes searrow sim simeq sqsubset
        sqsubseteq sqsupset sqsupseteq subset subseteq succ succeq supset supseteq swarrow to triangleleft triangleright twoheadleftarrow
        twoheadrightarrow uparrow vdash
        """);

    private static readonly FrozenSet<string> NegativeSpacingCommands = Words("""
        ! negmedspace negthickspace negthinspace
        """);

    private static readonly FrozenSet<string> FontSwitchCommands = Words("""
        bf cal it rm sf sl tt
        """);

    private static readonly FrozenSet<string> IgnoredCommands = Words("""
        displaystyle limits nolimits scriptstyle scriptscriptstyle textstyle
        """);

    private static readonly FrozenSet<string> SizeCommands = Words("""
        big Big bigg Bigg bigl Bigl biggl Biggl bigr Bigr biggr Biggr
        """);

    private static readonly FrozenSet<string> PlainWrappers = Words("""
        emph mathcal mathbf mathfrak mathit mathrm mathnormal mathscr mathsf mathtt mathup mbox overbrace pmb smash substack text textbf
        textit textmd textnormal textrm textsc textsf textsl texttt textup underbrace bm boldsymbol
        """);

    private static readonly FrozenSet<string> SpacingCommands =
        Words(", : ; > enspace enskip medspace quad qquad thickspace thinspace").Append(" ").ToFrozenSet(StringComparer.Ordinal);

    private static string[] Split(string words) => words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static FrozenSet<string> Words(string words) => Split(words).ToFrozenSet(StringComparer.Ordinal);

    private static FrozenDictionary<string, string> Pairs(string words, Func<string, string>? convert = null) =>
        Split(words).Chunk(2).ToFrozenDictionary(pair => pair[0], pair => convert is null ? pair[1] : convert(pair[1]), StringComparer.Ordinal);
}
