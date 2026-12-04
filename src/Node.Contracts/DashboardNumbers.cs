using System.Globalization;
namespace Node.Contracts;
/// <summary>Display only: never changes stored/exported integer counts.</summary>
public static class DashboardNumbers
{
 public static string Count(long value)
 {
  var magnitude=Math.Abs((decimal)value);
  var unit=magnitude>=100000000m?100000000m:magnitude>=10000m?10000m:1m;
  return unit==1m?value.ToString("N0",CultureInfo.InvariantCulture):Math.Round(value/unit,2,MidpointRounding.AwayFromZero).ToString("0.##",CultureInfo.InvariantCulture)+(unit==10000m?"万":"亿");
 }
}
