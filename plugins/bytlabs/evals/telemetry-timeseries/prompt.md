This BytLabs service keeps its `Order` aggregate on Postgres through Entity Framework. Add vehicle
GPS positions (vehicle id, timestamp, latitude, longitude, speed) stored on Cassandra, kept for 90
days, with a query for one vehicle's positions in a time range.
