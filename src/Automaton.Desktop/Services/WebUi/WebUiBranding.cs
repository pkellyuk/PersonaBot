using System;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// The Automaton mark, for the two surfaces a browser sees: the tab icon and
/// the Shell's own header.
/// </summary>
/// <remarks>
/// <para>
/// Carried as a data URI rather than served from a route, because the WebUI is
/// reached by two different paths - directly at the master's listener, and
/// proxied under <c>/webui/</c> where nginx strips the prefix - and an icon URL
/// that resolves correctly under both is more trouble than the bytes are worth.
/// A data URI also means the tab icon appears on the sign-in page, which is
/// served before any session exists and so could not reach a gated route.
/// </para>
/// <para>
/// This is <c>Automaton.UI/Assets/robot-logo.png</c> at 48px, the largest size
/// either a tab icon or the 22px header mark can use. The full asset is 512px
/// and thirty kilobytes, and every consumer here would only scale it down.
/// </para>
/// <para>
/// Both surfaces live in this project rather than in <c>index.html</c>, which is
/// shared with the in-app WebView embed - that sits in a desktop window already
/// carrying the application icon, and it has no tab to name.
/// </para>
/// </remarks>
public static class WebUiBranding
{
    /// <summary>The mark as a PNG data URI, usable in CSS or an img src.</summary>
    public const string IconDataUri = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAADAAAAAwCAYAAABXAvmHAAAPIUlEQVR42r2aeXxV1bXHv2ufc+6Qm0AAg8yiTMXYioqgiEZb+54FalF7rbZq5WMdWtvqq1ax+hpp3/ug0o+2Dn2vVdrq81UhjmWySlvjwOiACnGAQgTBQAIESG7uvefsvd4fNwlTQoKl73w+9/5xP2ftu9bev/Vb0xYO96msNOnyGqm6uMq2/TT+vqmjcW4iyGkC5aoMVud6CZIAQGgBbRQxm1RYI8JScfa1pTfP/6BtjfTctFe15nhlxgx3OOrI4bybnps2bYqP+9UFg4wlDe5CdXqKCfykCKhT1DnUKWibpCAGxBjECKqgoc0g8iZGn8FFVctuWrC53ZCLqxx7pY+AAZWVpm1nJtwzdZgL+BFOL/OSQQ+NHDZvUXUORUUQEDlobUURVVUUQUSM8WIe4htsNmpU0cc1cveu+PG8DQf+5z9kQOuO2OMrj4+VlIy4VYzc7MX9HrYlxKlGoEY6UrjrRxVVEGeM+F4iwOajXWrdrOijzfe8+ds3w4rKCr96RnX0mQ1oW2DczMknmkTwsBf3T40yIaoaCXifQelDGIM1Ir5XFGCz0XLyuauXTV/0XldGSFfKj591/iXim0eMZ1JRNowE8ZAjpjgHwkxR6ycC31nd40J71Ypb/lR1KCO8Qyp/9/k3eAn/EbUuZkNrRcTvjvIighGDMQYjpiAi3fJIERHjImtFSHhxP93/nBENS+54cXlFZYX/cfXHrksD9io/+QY/Ff+lzUYWVUTE6+r/jQjGGEIb0RJmaQmzZKMckY0wIgSej3SDXkTEoOrUqQuSwZT+Zw9rWHLHSx0aIR057Kl3ffXiIBXMsTkb4bRTyEiBcnCqeMajJd9Czob079GXYUcNoW/JUShK/Z7t/L1hI3W7txHzApKxJNZZjAgKqGqnkMLgvJjv5TPhRW9Mn/dMm44HG9BKW2NnTT4h8P0VqsQ1coKIdLzbhnyUJ3QRxfEiGjN7GHX0cXzr1As4a/h4yop77/d+fdN2Xl23gsdXPsuH29ZTmiyhKZchMD4xP4bTzhhTnXgGkBZx0dilN8//oLKy0sxopVivPUj17WtIlweJmFtoAn+wzVsnIqaznc/kW+jXo4zP9RvO2m21fOvUqTyY/jnH9x9BKpY8SCYVK2J0vxGkT55CY2YXKz9+l9OPPRmrlh2ZRmJ+0Cmg1KnzYn7che704T/p/7tMKkNNVc1eH0jPTXtVM6rscZOG3+YXx74ZZfKRiPid7XxLmOULA0bz+JW/4pPGTxnZ9zjuOO+HrG/YyOIPX+Odze+zrr6WtfUb+HDbemrq1vL2J2t4v24tyViSqV/4FxqadjCk90DumfoTlteuYsuurcS8GNqBh7Q6dhQUxwfla4OWF6959tX03LRXU1WjQmWl4c4ZevovJg1RL1ijShKnnQYmI4ZdLXuouurXgPAff76fP175AOsbNnLp779PJmzh5EEnsPrTj2jOZwClOJ6ivN9I3ty0mlQ8yZPTHmJo70Fc8vvruXPSj7Bq+cbs6+mZLOkcSoqKJ6qqGY280StufXYzd1aKSZfXCII69aZ78SClhRUOSXrGGHI25HfL5vDDimkAbNi+iW1N25k19XYeveI+7k/fSUk8RUm8mPu/PoNHr7iPu6fexrbdDaxv2IiI8IOzp/HIkicJW1mqK4p1Tp2fjBXj2VsQtIKXjam6uMqecu8F/TFyuW0JVTqJDXtDppIM4kx/fibWOcYfe1IBi6bgLoFXQF5ggsI+iOC3/+bv9+4Zx47FqmX6czNJxhKds9FexvFsNlQRufL0WRf0rZ5RHfkAfmQv9YtjqbA5Hwn4XQRLYn6M9Q0b+cbJX0VVceoYVNqfXsme3Pj0DMYdM4b3tnzA7uweAH4w96ecMGAUy2tX0TtVyuBeA7DOIiJ8fsAoFqz+C0f3KCOyUZehzjmNglSsJN+U+wbwgN8Kl7RGTkG7FTKdcySCBKP7jcCIAYHhZUN55prf8tbG98jZPOeOmohnCodpnQWByeVf5JQhn+eY3oPa1zq+3wgSQQLnXHezJtHIqRHSwAP+qb+YOgLnTrJ5K0LX0XbfqLu2fgO9inoQOYcRIRkkGH/sScS9GEcdEAcamnaQs3nyUUhN3VqcKr4xrN1W2zX+D2SkvBVVxo6998LjfONchRf341E+dIWyo+vHqSMZJJi1+L9x2la4FAgwG2YZVDqARdc/RsKPAZCN8lz48LV80riFRJAonHGr0kaEVKzoEIGsAxipc17cT0ouPMtXZUJrgqKHk2M6dQw/aiipeFGraCFoh1FIWUkfAs9vh1Dg+Zw4aDQDevYl8AMKVU1BpimXYcuuugIUDyNrFRFUmOCLUK5OkcNMkZ1zzPzarXzu6OGt6ZnsLbwOWCrmBTyQ/tlBWoDw/tZ1XP6HGzCeOQwYIeoUoNwgDFbr9p5p97GI1+oybh/6E6RbcGiT8cXrLN06xAmIqFMEBhtVLW3lX/kM9Ud7bADY3FjHvPdewoghcha7z8d1wvHavdr9oKCmTlHoZQSJf5Y1DjxT1ULK8PSqRcxeMgffeHj7fIzI4Thqt4pQQeL+kVhLWr96Jkv4w+X3Mu3xm9myq46ykj7kozxlxX04Z+QE+vUow6keFm129fiKZkUk+Y+egmrBi/62dimbG+tYtuGtdmyrKg+98ig/m3ITXxx5xpE5CRHUuZwRaBQjnxGMe/MjI8LGnVv4yfN30dC8g7Li3vRJldInVUpZcW+yUY7b581i084tGDFd5j1d0qgRBHYaFTaJMSDdX1GQ/Xi7bUeffecFtjZtxzc+TblmmnMtNOdaaMo144nH1j0NPPPOC/vJtKXoh8XioipGUNjko6wRI+O00FXr8vGMR2hDmnMZbLsSBUHfeIwsO5aSRHEh/zlArldRT3zj7Sdj1dGUayYVLyLwgoPkOuuIFU5AVvuqZgnKtO62Sxozu+mdKqW8/0h6Joqx6tqd8vqzvs21Ey+D1gx132SukPRJuwFGBKuOnolixg0dw7r6WnZkdtEjUdw1vARRVUR0iYy/e/IIjPeuiCS0ICmdwSYTtvCtsVP53lnfpjheRGGRvY7a3YDUkVxTrpmHXnmMP77xHEVB8lAuqWJE1GlG0RMEYNysr77ux4PTo1zoOspIjTHsbtnDDedcxdUTLuWptxfy1KoFNOdaOHHQaL478XIGlvbDqcOIoTmf4eHXn6B63bJCr2n4aVx9xjdJxZLt72xurOO/Xvsf3vmkhlQ8RfqkSVw0ZhK/ff2P3P/y7+iZLMF2kGKrqvUTgbHZ8NXlt8yr8AAGfnlUDy8RnOdC5wTMgTVwJmzh+H4jmHn+rTxY/Qdun3cP1lkCz+evHy1hee0q/nX0WSRjCSJn+fFz/8nsJU9SFEvSks8xf/VituzayrmfOxMjwvbmnVz1vz9m8YevUZrswae7tzH3rQUkghjfPfNyqtcto253fcdFvojzEr5n827W5pc+XGkAJMYTUXO+yRS6b3og7rNhjknl59CcyzB76RzGDCrnyWkP8fy1s7nx7Kt4d/P7PL1qEUYMy2rfYsHqv3DhmK/w3NUP89w1DzP1xPOYv3oxy2vfxojh6VWLeHfz+/zbOd/h+Wtn88SVD3LiwNHMXjKH5lyGSeVfpCXMdQRJNUa8KJPflQ/zcwFMRWWFv/zGeVtBH/WSgSh0SAMDS/tTt6eBHc2NfGnUGRx31BCSQYJLx36NVLyIdfW1ANRu30TOhlxw4nmUFvWkV1FPLhpzHjkbsmH7JgDW1deSihdxySnnkwwSDCs7hrNHnsb2zE7q9tQzqLR/Z+xjvUQgKL9fdfsL9RWVFb6p5myHIlbM3VE2bBYjpiMP2rq7nrLiXvRMlvD6+jfYuqceVWXeey+RybcwpPdAAAaV9icwPi/UvEwuypMNc7xQU01gfAaV9gNgSO+BZPItzF+9GFWlbnc9Sze8Tc9ECWXFfdi6u77D4GV8MVE23OM5ZqFINdXOo7pa0+Vpb/HVzzQO/PJIDYpi59p8ZNu6cm3pcVMuwyWnnE9jy26eWrWQV9YuZ/6av/LU2wsZ2mcwd5z3Q1LxFANKj6bm07U8/+6LvPr3lVS9vYAXP3iFc0dN5LozL8OIx5BeA/jbR0tZuOavvLZ+JY+vfIZ3Nq/hOxMu5UujzmDWX35DQ/MOAi/Ym/GC9Ytins2Fdyy7dd6f0+Vpr+b7Nc4DqKmqIT037e3QjUu1KTXZTwQDCy1uMYoS92PU7thEn+JeXDfxMopjRXxUv54dzY2MP/Zkfj7lJo47agiRiwg8nzOGjaUlzLJ22wbyNs/5n/8yd3zlBkriKayzlCZ7MH7oGLY1bWd9w8ckggTXTbyMG8+5ijlvzWPOm3+iJF7cHq1bmcePWvIrjhmavLqcclM1o8rtVwO0NUzH3zVptMRjK1FNthY67ayUj/J896wr+M6ES/8pE45HljzBr195jFhrLX1Ac7fZutzYlTcv+mjf5m6H7fWxM6dcFEvFnrL5yOIwSKHiVJQ92SYG9xrAFwaOpkeimLC1l7NviqwoqtoKAQhtiBHZL9i3FTiB57M728S7mz9g084tlCRStP1Xa5boTOB7NhNOXXHbvOc7b68fNOCY8j0/FX8oyoYWVWk7Cc8YsmGeXJTD6aH7ANqNQZy2Gh/34ySC2D7BSx0iePHARM2561ZMn/+bjkZNcsjh3j1TrvcTsQddaHHW2bYpTWGEJEdyxodTbc+BVNUaz3jiG2wuvG7FLR0r360h37i7Jn/diwezxTM9/n+HfG6XDcNpK29Z8OxhD/kAPq7+2FVUVvhL/v2l1f3OGjZfPHOyn4wNUetEIZLWVtARU1ywxhPPL4oZF9olriU7deVti17tasx6yFZimxFLf/pS3bDTjn4078dbRGSsnwyK1DlRJQLVf2DQ7UCc8cTzkzGjVneqtXcuWxq7ZvMDf9qWnpv2Fn5/oT2iVw3Gz/zaUElwIypXeHG/l1qHy1vcvlcNVA4+nQOuGhgxxrReNYiy4Q6DPJbPR/e9OX3+xiN61aCzyx5n3ntB/xD3dVQuVHVjTeAVi0jrZQ9tveyh+1z22PtRVVxom0R4A8zT1uafWnnLwrp9qfyfcVul/TQqeNnsi8vxv7xwhDg3QZ07HeQE1A1BKFWVpCiqollBdqphoyCrxZiluGjJspvmrduPNKh2zOCwWhb/B/i5oSiajzu7AAAAAElFTkSuQmCC";

    /// <summary>The tab icon, for injecting into a page head.</summary>
    public const string FaviconLink =
        "\n<link rel=\"icon\" type=\"image/png\" href=\"" + IconDataUri + "\">\n";

    /// <summary>
    /// Paints the Shell's header mark over the placeholder gradient block that
    /// index.html ships. Concatenated rather than written as a raw literal: a
    /// raw literal cannot take the data URI inline, because its delimiters have
    /// to sit on their own lines.
    /// </summary>
    public const string HeaderMarkStyle =
        "<style>\n" +
        "  .brand .mark {\n" +
        // contain, so the mark keeps its proportions if the header size changes.
        "    background: url(\"" + IconDataUri + "\") center / contain no-repeat;\n" +
        "    box-shadow: none;\n" +
        "    border-radius: 0;\n" +
        "  }\n" +
        "</style>\n";
}
