using Bogus;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics;
using StackExchange.Redis;
using System.Text.Json;

// Mongo Models
public class StudentDocument
{
    public ObjectId Id { get; set; }
    public int SqlId { get; set; }
    public string FullName { get; set; }
    public string GroupName { get; set; }
    public List<TranscriptItem> Transcript { get; set; } = new();
}

public class TranscriptItem
{
    public string CourseName { get; set; }
    public int Grade { get; set; }
}

public class BenchmarkDbContext : DbContext
{
    public DbSet<SqlUser> Users { get; set; }
    public DbSet<SqlStudent> Students { get; set; }
    public DbSet<SqlGroup> Groups { get; set; }
    public DbSet<SqlEnrollment> Enrollments { get; set; }
    public DbSet<SqlGrade> Grades { get; set; }
    public DbSet<SqlCourseOffering> CourseOfferings { get; set; }
    public DbSet<SqlCourse> Courses { get; set; }
    public DbSet<SqlSemester> Semesters { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseSqlServer("Server=localhost;Database=UniversityDB;Trusted_Connection=True;TrustServerCertificate=True;");
}

// SQL Models

[Table("Users")]
public class SqlUser
{
    [Column("id")] public int Id { get; set; }
    [Column("username")] public string Username { get; set; }
    [Column("password_hash")] public string PasswordHash { get; set; }
    [Column("email")] public string Email { get; set; }
}

[Table("Students")]
public class SqlStudent
{
    [Column("id")] public int Id { get; set; }
    [Column("group_id")] public int GroupId { get; set; }
    [Column("first_name")] public string FirstName { get; set; }
    [Column("last_name")] public string LastName { get; set; }
    [Column("user_id")] public int UserId { get; set; }
    [Column("student_record_book_number")] public string StudentRecordBookNumber { get; set; }
}

[Table("Groups")]
public class SqlGroup
{
    [Column("id")] public int Id { get; set; }
    [Column("name")] public string Name { get; set; }
}

[Table("Enrollments")]
public class SqlEnrollment
{
    [Column("id")] public int Id { get; set; }
    [Column("student_id")] public int StudentId { get; set; }
    [Column("course_offering_id")] public int CourseOfferingId { get; set; }
}

[Table("Grades")]
public class SqlGrade
{
    [Column("id")] public int Id { get; set; }
    [Column("enrollment_id")] public int EnrollmentId { get; set; }
    [Column("grade_value")] public int? GradeValue { get; set; }
    [Column("modified_by_user_id")] public int ModifiedByUserId { get; set; }
}

[Table("CourseOfferings")]
public class SqlCourseOffering
{
    [Column("id")] public int Id { get; set; }
    [Column("course_id")] public int CourseId { get; set; }
    [Column("semester_id")] public int SemesterId { get; set; }
}

[Table("Courses")]
public class SqlCourse
{
    [Column("id")] public int Id { get; set; }
    [Column("name")] public string Name { get; set; }
    [Column("credits")] public decimal Credits { get; set; }
    [Column("department_id")] public int DepartmentId { get; set; }
}

[Table("Semesters")]
public class SqlSemester
{
    [Column("id")] public int Id { get; set; }
    [Column("name")] public string Name { get; set; }
    [Column("start_date")] public DateTime StartDate { get; set; }
    [Column("end_date")] public DateTime EndDate { get; set; }
}


class Program
{
    static async Task Main(string[] args)
    {
        Console.WriteLine("=== WORK STARTED ===");

        using (var generatorContext = new BenchmarkDbContext())
        {
            var studentsCount = await generatorContext.Students.CountAsync();
            if (studentsCount < 1000)
            {
                Console.WriteLine($"SQL database has few students ({studentsCount}). Generating...");
                await GenerateFakeData(generatorContext);
            }
            else
            {
                Console.WriteLine($"Data already exists ({studentsCount} students).");
            }
        } 

        using var sqlContext = new BenchmarkDbContext();

        var mongoClient = new MongoClient("mongodb://localhost:27017");
        var mongoDb = mongoClient.GetDatabase("UniversityNoSQL");
        var mongoCollection = mongoDb.GetCollection<StudentDocument>("students_archive");

        Console.WriteLine("\n--- Starting data migration to MongoDB... ---");

        await mongoCollection.DeleteManyAsync(FilterDefinition<StudentDocument>.Empty);

        Console.WriteLine("Fetching SQL data into memory...");

        var students = await sqlContext.Students.AsNoTracking().ToListAsync();
        var enrollments = await sqlContext.Enrollments.AsNoTracking().ToListAsync();
        var grades = await sqlContext.Grades.AsNoTracking().ToListAsync();
        var offerings = await sqlContext.CourseOfferings.AsNoTracking().ToListAsync();
        var courses = await sqlContext.Courses.AsNoTracking().ToListAsync();
        var groups = await sqlContext.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name);

        Console.WriteLine("Processing data...");

        var documents = new List<StudentDocument>();

        foreach (var s in students)
        {
            var doc = new StudentDocument
            {
                SqlId = s.Id,
                FullName = $"{s.FirstName} {s.LastName}",
                GroupName = groups.ContainsKey(s.GroupId) ? groups[s.GroupId] : "Unknown"
            };

            var studentEnrollments = enrollments.Where(e => e.StudentId == s.Id);

            foreach (var enr in studentEnrollments)
            {
                var grade = grades.FirstOrDefault(g => g.EnrollmentId == enr.Id);
                var offering = offerings.FirstOrDefault(o => o.Id == enr.CourseOfferingId);

                if (grade != null && grade.GradeValue.HasValue && offering != null)
                {
                    var course = courses.FirstOrDefault(c => c.Id == offering.CourseId);
                    if (course != null)
                    {
                        doc.Transcript.Add(new TranscriptItem
                        {
                            CourseName = course.Name,
                            Grade = grade.GradeValue.Value
                        });
                    }
                }
            }
            documents.Add(doc);
        }

        if (documents.Any())
        {
            await mongoCollection.InsertManyAsync(documents);
            Console.WriteLine($"Successfully migrated {documents.Count} documents to MongoDB.");
        }

        Console.WriteLine("\n--- Performance Testing ---");

        int targetId = students[students.Count / 2].Id;
        Console.WriteLine($"Searching for student with SQL ID: {targetId}");

        // SQL Benchmark
        var sw = Stopwatch.StartNew();
        var sqlResult = await sqlContext.Students
            .Where(s => s.Id == targetId)
            .Select(s => new
            {
                Name = s.FirstName + " " + s.LastName,
                Grades = sqlContext.Enrollments
                    .Where(e => e.StudentId == s.Id)
                    .Join(sqlContext.Grades, e => e.Id, g => g.EnrollmentId, (e, g) => g.GradeValue)
                    .ToList()
            })
            .FirstOrDefaultAsync();
        sw.Stop();
        Console.WriteLine($"[SQL] JOIN query: {sw.Elapsed.TotalMilliseconds:F4} ms");

        // NoSQL Benchmark
        sw.Restart();
        var mongoResult = await mongoCollection
            .Find(x => x.SqlId == targetId)
            .FirstOrDefaultAsync();
        sw.Stop();
        Console.WriteLine($"[NoSQL] Find query: {sw.Elapsed.TotalMilliseconds:F4} ms");

        // Redis
        Console.WriteLine("\n--- Testing Redis (Key-Value) ---");

        using var redis = ConnectionMultiplexer.Connect("localhost");
        var db = redis.GetDatabase();

        string cacheKey = $"student:{targetId}";

        Console.WriteLine("Attempt 1: Reading from Redis cache...");

        sw.Restart();
        string cachedData = await db.StringGetAsync(cacheKey);
        sw.Stop();

        if (string.IsNullOrEmpty(cachedData))
        {
            Console.WriteLine($"[MISS] Cache empty ({sw.Elapsed.TotalMilliseconds:F4} ms). Fetching from DB...");

            var student = await mongoCollection.Find(x => x.SqlId == targetId).FirstOrDefaultAsync();

            string json = JsonSerializer.Serialize(student);

            await db.StringSetAsync(cacheKey, json, TimeSpan.FromMinutes(10));
            Console.WriteLine("Data saved to Redis.");
        }
        else
        {
            Console.WriteLine($"[HIT] Found in cache! ({sw.Elapsed.TotalMilliseconds:F4} ms)");
        }

        // Attempt 2
        Console.WriteLine("Attempt 2: Reading from Redis cache again...");
        sw.Restart();
        cachedData = await db.StringGetAsync(cacheKey);
        sw.Stop();

        if (!string.IsNullOrEmpty(cachedData))
        {
            Console.WriteLine($"[HIT] Data retrieved instantly! ({sw.Elapsed.TotalMilliseconds:F4} ms)");
        }

        Console.WriteLine("\n=== WORK COMPLETED ===");
        Console.ReadLine(); 
    }

    static async Task GenerateFakeData(BenchmarkDbContext db)
    {
        var faker = new Faker("en");

        // Ensure Groups exist
        var groupIds = await db.Groups.Select(g => g.Id).ToListAsync();
        if (!groupIds.Any()) throw new Exception("Create at least one group in the database!");

        // Ensure Courses exist
        if (!await db.Courses.AnyAsync())
        {
            Console.WriteLine("Generating Courses...");
            var courses = new List<SqlCourse>
            {
                new SqlCourse { Name = "Database Systems", Credits = 5.0m, DepartmentId = 1 },
                new SqlCourse { Name = "Higher Mathematics", Credits = 4.0m, DepartmentId = 1 },
                new SqlCourse { Name = "Object-Oriented Programming", Credits = 5.0m, DepartmentId = 1 },
                new SqlCourse { Name = "Philosophy", Credits = 3.0m, DepartmentId = 1 },
                new SqlCourse { Name = "Computer Networks", Credits = 4.5m, DepartmentId = 1 }
            };
            await db.Courses.AddRangeAsync(courses);
            await db.SaveChangesAsync();
        }

        // Ensure Semesters exist
        if (!await db.Semesters.AnyAsync())
        {
            Console.WriteLine("Generating Semesters...");
            await db.Semesters.AddAsync(new SqlSemester
            {
                Name = "Autumn 2024",
                StartDate = DateTime.Now,
                EndDate = DateTime.Now.AddMonths(4)
            });
            await db.SaveChangesAsync();
        }
        var firstSemesterId = await db.Semesters.Select(s => s.Id).FirstOrDefaultAsync();

        // Ensure CourseOfferings exist
        if (!await db.CourseOfferings.AnyAsync())
        {
            var courses = await db.Courses.ToListAsync();
            var offerings = courses.Select(c => new SqlCourseOffering
            {
                CourseId = c.Id,
                SemesterId = firstSemesterId
            }).ToList();

            await db.CourseOfferings.AddRangeAsync(offerings);
            await db.SaveChangesAsync();
        }
        var allOfferings = await db.CourseOfferings.ToListAsync();

        // Create Users
        Console.WriteLine("Creating 1000 users...");
        var users = new List<SqlUser>();
        for (int i = 0; i < 1000; i++)
        {
            users.Add(new SqlUser
            {
                Username = $"u{Guid.NewGuid().ToString().Replace("-", "").Substring(0, 10)}",
                PasswordHash = "hash",
                Email = $"e{Guid.NewGuid().ToString().Replace("-", "").Substring(0, 10)}@test.com"
            });
        }
        await db.Users.AddRangeAsync(users);
        await db.SaveChangesAsync();

        // Create Students
        Console.WriteLine("Creating 1000 students with grades...");
        var students = new List<SqlStudent>();
        var enrollments = new List<SqlEnrollment>();
        var grades = new List<SqlGrade>();
        var random = new Random();

        foreach (var user in users)
        {
            students.Add(new SqlStudent
            {
                FirstName = faker.Name.FirstName(),
                LastName = faker.Name.LastName(),
                GroupId = groupIds[random.Next(groupIds.Count)],
                UserId = user.Id,
                StudentRecordBookNumber = "BK" + Guid.NewGuid().ToString().Substring(0, 8).ToUpper()
            });
        }
        await db.Students.AddRangeAsync(students);
        await db.SaveChangesAsync();

        foreach (var student in students)
        {
            int gradesCount = random.Next(2, 4);

            var selectedOfferings = allOfferings
                                    .OrderBy(x => random.Next())
                                    .Take(gradesCount)
                                    .ToList();

            foreach (var offering in selectedOfferings)
            {
                var enrollment = new SqlEnrollment
                {
                    StudentId = student.Id,
                    CourseOfferingId = offering.Id
                };
                enrollments.Add(enrollment);
            }
        }
        await db.Enrollments.AddRangeAsync(enrollments);
        await db.SaveChangesAsync();

        foreach (var enrollment in enrollments)
        {
            grades.Add(new SqlGrade
            {
                EnrollmentId = enrollment.Id,
                GradeValue = random.Next(60, 100),
                ModifiedByUserId = 1
            });
        }
        await db.Grades.AddRangeAsync(grades);
        await db.SaveChangesAsync();

        Console.WriteLine("Data successfully generated with transcript history.");
    }
}